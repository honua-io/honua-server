// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Diagnostics;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class GeoprocessingInputBoundsTests
{
    private const long InlineLimitBytes = 1024;

    [UnitTest]
    public async Task WriteAsync_StoredArtifactLargerThanItsReceipt_StopsReadingAtTheLimit()
    {
        var descriptor = new CustomCodeArtifactDescriptor
        {
            JobId = "job-1",
            Attempt = 1,
            Name = "result",
            ObjectKey = "artifacts/job-1/result.geojson",
            ContentType = "application/geo+json",
            SizeBytes = 16,
            State = "available",
        };
        var reference = descriptor.Serialize();
        var stored = new CountingZeroStream(totalBytes: 64L * 1024 * 1024);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.DownloadAsync(descriptor.ObjectKey, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Stream?>(stored));

        var write = () => GeoprocessingImportArtifactWriter.WriteAsync(
            reference,
            SucceededJob(reference),
            Stream.Null,
            featureStreams: null,
            maximumBytes: InlineLimitBytes,
            maximumInlineBytes: InlineLimitBytes,
            CancellationToken.None,
            storage);

        await write.Should().ThrowAsync<InvalidDataException>();
        stored.BytesRead.Should().BeLessThan(1024 * 1024);
    }

    [UnitTest]
    public void Accept_IncludedContentLongerThanTheCeiling_IsRejectedBeforeDecoding()
    {
        var oversized = new string('A', GpDiagnosticEvidence.MaxInputBytes / 3 * 4 + 8) + "!";
        var evidence = new GpDiagnosticEvidence
        {
            JobId = "job-1",
            InputExport = new GpDiagnosticInputExport
            {
                AuthorizedBy = "admin-1",
                Included = [new GpDiagnosticIncludedInput { Id = "input-1", ContentIncluded = true, ContentBase64 = oversized }],
            },
        };

        var accept = () => GpDiagnosticEvidenceBuilder.Accept(evidence);

        accept.Should().Throw<GpDiagnosticBundleException>().WithMessage("*byte ceiling*");
    }

    private static ExecutionJobRecord SucceededJob(string reference) => new()
    {
        OperationId = "job-1",
        Status = ExecutionJobStatus.Succeeded,
        AttemptCount = 1,
        ArtifactReferences = [reference],
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.AwsBatch,
            Backend = "local",
            WorkloadName = "test",
        },
    };

    private sealed class CountingZeroStream(long totalBytes) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => totalBytes;
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, totalBytes - BytesRead);
            Array.Clear(buffer, offset, read);
            BytesRead += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
