// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Server.Features.Infrastructure.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.FileStorage;

public sealed class ArtifactHostResponseBudgetTests
{
    private const long LargeArtifactBytes = 11 * 1024 * 1024;

    [UnitTest]
    public async Task ReadFullAsync_ContainerHost_StreamsArtifactLargerThanTheLambdaBudget()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var metadata = Metadata();
        storage.DownloadIfMatchAsync(metadata.FileId, metadata.ETag!, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream(new byte[LargeArtifactBytes])));
        var reader = new ArtifactByteReader(storage, [], [], Options.Create(new CloudStorageOptions()))
        {
            MaxDirectResponseBytes = null
        };

        var range = await reader.ReadRangeAsync(metadata, rangeHeader: null, CancellationToken.None);
        var full = await reader.ReadFullAsync(metadata, CancellationToken.None);

        range.Outcome.Should().Be(ArtifactRangeOutcome.Full);
        full.Outcome.Should().Be(ArtifactRangeOutcome.Full);
        await using var body = full.Stream!;
        body.Length.Should().Be(LargeArtifactBytes);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("bytes=0-")]
    public async Task ReadRangeAsync_LambdaHost_RefusesResponsesOverTheLambdaBudget(string? rangeHeader)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var reader = new ArtifactByteReader(storage, [], [], Options.Create(new CloudStorageOptions()))
        {
            MaxDirectResponseBytes = ArtifactByteReader.LambdaMaxDirectResponseBytes
        };

        var result = await reader.ReadRangeAsync(Metadata(), rangeHeader, CancellationToken.None);

        result.Outcome.Should().Be(ArtifactRangeOutcome.TooLarge);
        await storage.DidNotReceive().DownloadIfMatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("bytes=0-", nameof(ArtifactRangeOutcome.Full))]
    [InlineData("bytes=1-", nameof(ArtifactRangeOutcome.TooLarge))]
    [InlineData("bytes=0-17825791", nameof(ArtifactRangeOutcome.TooLarge))]
    public async Task ReadRangeAsync_ContainerHostRangeOverTheBufferBudget_StreamsOnlyTheWholeObject(
        string rangeHeader, string expected)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var reader = new ArtifactByteReader(storage, [], [], Options.Create(new CloudStorageOptions()))
        {
            MaxDirectResponseBytes = null
        };

        var result = await reader.ReadRangeAsync(
            Metadata() with { SizeBytes = 2 * ArtifactByteReader.MaxBufferedRangeBytes }, rangeHeader, CancellationToken.None);

        result.Outcome.Should().Be(Enum.Parse<ArtifactRangeOutcome>(expected), "a buffered range never holds more than the buffer budget in memory");
        await storage.DidNotReceive().DownloadIfMatchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static CloudFile Metadata() => new()
    {
        FileId = "exports/parcels/v1/parcels.parquet",
        FileName = "parcels.parquet",
        StoragePath = "exports/parcels/v1/parcels.parquet",
        ContentType = "application/vnd.apache.parquet",
        SizeBytes = LargeArtifactBytes,
        UploadedAt = DateTimeOffset.Parse("2026-12-03T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
        ETag = "generation-1",
        Provider = CloudStorageProvider.Local
    };
}
