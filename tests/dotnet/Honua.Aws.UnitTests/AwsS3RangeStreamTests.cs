// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

public sealed class AwsS3RangeStreamTests
{
    private const string ETag = "\"revision-1\"";

    private static CloudObjectRange Tile(long offset, string expectedETag)
        => new() { Bucket = "bucket", Key = "tile", Offset = offset, Length = 4, ExpectedETag = expectedETag };

    [UnitTest]
    public async Task ReadPinnedRangeStreamAsync_ExpectedETag_PinsTheRangeAndStreamsWithoutBuffering()
    {
        using var body = new TrackingStream([10, 11, 12, 13]);
        using var s3 = new StubS3Client { Body = body };

        var stream = await new AwsS3RangeReader(s3).ReadPinnedRangeStreamAsync(Tile(8, ETag));

        Assert.Equal(ETag, s3.LastRequest!.EtagToMatch);
        Assert.Equal("bytes=8-11", s3.LastRequest.ByteRange.FormattedByteRange);
        Assert.Equal(0, body.BytesRead);

        using (var copy = new MemoryStream())
        {
            await stream.CopyToAsync(copy);
            Assert.Equal([10, 11, 12, 13], copy.ToArray());
        }

        Assert.False(body.Disposed);
        await stream.DisposeAsync();
        Assert.True(body.Disposed);
    }

    [UnitTest]
    public async Task ReadPinnedRangeStreamAsync_ReplacedOrMissingObject_MapsTheProviderStatus()
    {
        using var s3 = new StubS3Client { Failure = HttpStatusCode.PreconditionFailed };
        var reader = new AwsS3RangeReader(s3);

        await Assert.ThrowsAsync<CloudFileRevisionChangedException>(() => reader.ReadPinnedRangeStreamAsync(Tile(0, ETag)));

        s3.Failure = HttpStatusCode.NotFound;
        await Assert.ThrowsAsync<FileNotFoundException>(() => reader.ReadPinnedRangeStreamAsync(Tile(0, ETag)));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => reader.ReadPinnedRangeStreamAsync(Tile(0, " ")));
    }

    private sealed class StubS3Client() : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public Stream? Body { get; init; }

        public HttpStatusCode? Failure { get; set; }

        public GetObjectRequest? LastRequest { get; private set; }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Failure is { } status
                ? throw new AmazonS3Exception("refused") { StatusCode = status }
                : Task.FromResult(new GetObjectResponse { ResponseStream = Body });
        }
    }

    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public long BytesRead { get; private set; }

        public bool Disposed { get; private set; }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            BytesRead += Length - Position;
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            BytesRead += read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
