// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.StagedUploads;

// GC.GetTotalMemory covers the whole process, so this runs alone.
[CollectionDefinition(nameof(StagedUploadMemoryTests), DisableParallelization = true)]
public sealed class StagedUploadMemoryIsolation;

[Collection(nameof(StagedUploadMemoryTests))]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadMemoryTests : IAsyncLifetime
{
    private const int PartBytes = 16 * 1024 * 1024;
    private const int PartCount = 160;
    private const long MaxRetainedBytes = 64L * 1024 * 1024;
    private static readonly byte[] _block = RandomNumberGenerator.GetBytes(1024 * 1024);

    private readonly WebAppFixture _fixture = new WebAppFixture().UseKestrel().OverrideConfiguration(new Dictionary<string, string?>
    {
        ["StagedUploads:PartBytes"] = PartBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
    });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [ScaleTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task MultiGigabyteUpload_RetainsBoundedMemory()
    {
        var http = _fixture.CreateAdminClient();
        http.Timeout = TimeSpan.FromMinutes(10);
        using var client = new UploadSessionClient(http);
        using var created = await client.CreateAsync(
            UploadSessionClient.Describe([]) with { SizeBytes = (long)PartBytes * PartCount, Sha256 = Convert.ToHexString(Digest(PartCount)) },
            Guid.NewGuid().ToString("N"));
        var id = (await UploadSessionClient.ReadSessionAsync(created)).SessionId;
        var partDigest = Digest(parts: 1);
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        long peak = 0;

        for (var number = 1; number <= PartCount; number++)
        {
            using var response = await client.PutPartAsync(id, number, new SyntheticPart(), partDigest);
            await UploadSessionClient.ShouldSucceedAsync(response);
            peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: false) - baseline);
        }

        var completion = client.CompleteSessionAsync(id);
        while (!completion.IsCompleted)
        {
            peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: false) - baseline);
            await Task.Delay(50);
        }

        (await completion).SizeBytes.Should().Be((long)PartBytes * PartCount);
        (GC.GetTotalMemory(forceFullCollection: true) - baseline).Should().BeLessThan(MaxRetainedBytes);
        peak.Should().BeLessThan((long)PartBytes * PartCount / 4, "the file is streamed, never held");
    }

    private static byte[] Digest(int parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var block = 0; block < parts * (PartBytes / _block.Length); block++)
        {
            hash.AppendData(_block);
        }

        return hash.GetHashAndReset();
    }

    private sealed class SyntheticPart : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var written = 0; written < PartBytes; written += _block.Length)
            {
                await stream.WriteAsync(_block);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = PartBytes;
            return true;
        }
    }
}
