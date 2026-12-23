// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.StagedUploads;

// The managed heap belongs to the whole process, so this runs alone.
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
        var baseline = LiveBytes();
        long peak = 0;

        for (var number = 1; number <= PartCount; number++)
        {
            var upload = client.PutPartAsync(id, number, new SyntheticPart(), partDigest);
            peak = Math.Max(peak, await PeakLiveBytesAsync(upload) - baseline);
            await UploadSessionClient.ShouldSucceedAsync(await upload);
        }

        var completion = client.CompleteSessionAsync(id);
        peak = Math.Max(peak, await PeakLiveBytesAsync(completion) - baseline);

        (await completion).SizeBytes.Should().Be((long)PartBytes * PartCount);
        peak.Should().BeLessThan(MaxRetainedBytes, "the file is streamed, never held");
        (LiveBytes() - baseline).Should().BeLessThan(MaxRetainedBytes);
    }

    // Measured while the request runs, so a part or file held only for its own request is seen too.
    private static async Task<long> PeakLiveBytesAsync(Task request)
    {
        var peak = LiveBytes();
        while (!request.IsCompleted)
        {
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromMilliseconds(5)));
            peak = Math.Max(peak, LiveBytes());
        }

        return peak;
    }

    // Uncollected garbage depends on how many processors the machine has, so only what is still in use counts.
    private static long LiveBytes()
    {
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: false);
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
