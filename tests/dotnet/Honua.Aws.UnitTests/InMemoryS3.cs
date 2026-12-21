// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using NSubstitute;

namespace Honua.Aws.UnitTests;

// An S3 client double that keeps objects and multipart uploads in memory and answers the way S3 does for
// the calls the staged content store makes. Tests replace single calls on Client to inject faults. Listings
// return two entries a page and, like S3, resume after the last entry returned, so callers have to follow
// continuation markers while they delete.
internal sealed class InMemoryS3
{
    private const int ListPageSize = 2;
    private readonly ConcurrentDictionary<string, StoredObject> _objects = new();
    private readonly ConcurrentDictionary<string, OpenUpload> _uploads = new();

    public InMemoryS3()
    {
        Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => PutAsync(call.Arg<PutObjectRequest>()));
        Client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Get(call.Arg<GetObjectRequest>()));
        Client.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Delete(call.Arg<DeleteObjectRequest>()));
        Client.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => DeleteMany(call.Arg<DeleteObjectsRequest>()));
        Client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(call => ListObjects(call.Arg<ListObjectsV2Request>()));
        Client.InitiateMultipartUploadAsync(Arg.Any<InitiateMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Initiate(call.Arg<InitiateMultipartUploadRequest>()));
        Client.UploadPartAsync(Arg.Any<UploadPartRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => UploadPartAsync(call.Arg<UploadPartRequest>()));
        Client.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Complete(call.Arg<CompleteMultipartUploadRequest>()));
        Client.AbortMultipartUploadAsync(Arg.Any<AbortMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Abort(call.Arg<AbortMultipartUploadRequest>()));
        Client.ListMultipartUploadsAsync(Arg.Any<ListMultipartUploadsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => ListUploads(call.Arg<ListMultipartUploadsRequest>()));
    }

    public IAmazonS3 Client { get; } = Substitute.For<IAmazonS3>();

    public IReadOnlyCollection<string> ObjectKeys => [.. _objects.Keys];

    public IReadOnlyCollection<string> OpenUploadIds => [.. _uploads.Keys];

    public ConcurrentQueue<UploadPartRequest> SentParts { get; } = new();

    public byte[] Read(string key) => _objects[key].Content;

    public void Replace(string key, byte[] content) => _objects[key] = Stored(content);

    public string StartUpload(string key)
    {
        var uploadId = Guid.NewGuid().ToString("N");
        _uploads[uploadId] = new OpenUpload(key);
        return uploadId;
    }

    public static AmazonS3Exception Failure(string errorCode, HttpStatusCode status, string message = "S3 refused the request.")
        => new(message, ErrorType.Sender, errorCode, "request-id", status);

    private async Task<PutObjectResponse> PutAsync(PutObjectRequest request)
    {
        using var copy = new MemoryStream();
        await request.InputStream.CopyToAsync(copy);
        if (request.IfNoneMatch == "*" && _objects.ContainsKey(request.Key))
        {
            throw Failure("PreconditionFailed", HttpStatusCode.PreconditionFailed);
        }

        var stored = Stored(copy.ToArray());
        _objects[request.Key] = stored;
        return new PutObjectResponse { ETag = stored.QuotedETag };
    }

    private Task<GetObjectResponse> Get(GetObjectRequest request)
    {
        if (!_objects.TryGetValue(request.Key, out var stored))
        {
            throw Failure("NoSuchKey", HttpStatusCode.NotFound);
        }

        if (request.EtagToMatch is { } expected && expected != stored.QuotedETag)
        {
            throw Failure("PreconditionFailed", HttpStatusCode.PreconditionFailed);
        }

        return Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream(stored.Content), ETag = stored.QuotedETag });
    }

    private Task<DeleteObjectResponse> Delete(DeleteObjectRequest request)
    {
        _objects.TryRemove(request.Key, out _);
        return Task.FromResult(new DeleteObjectResponse());
    }

    private Task<DeleteObjectsResponse> DeleteMany(DeleteObjectsRequest request)
    {
        foreach (var key in request.Objects)
        {
            _objects.TryRemove(key.Key, out _);
        }

        return Task.FromResult(new DeleteObjectsResponse());
    }

    private Task<ListObjectsV2Response> ListObjects(ListObjectsV2Request request)
    {
        var matching = _objects
            .Where(entry => entry.Key.StartsWith(request.Prefix, StringComparison.Ordinal)
                && string.CompareOrdinal(entry.Key, request.ContinuationToken ?? string.Empty) > 0)
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .ToList();
        var page = matching.Take(ListPageSize).ToList();
        var truncated = matching.Count > ListPageSize;
        return Task.FromResult(new ListObjectsV2Response
        {
            S3Objects = [.. page.Select(entry => new S3Object { Key = entry.Key, ETag = entry.Value.QuotedETag })],
            IsTruncated = truncated,
            NextContinuationToken = truncated ? page[^1].Key : null,
        });
    }

    private Task<InitiateMultipartUploadResponse> Initiate(InitiateMultipartUploadRequest request)
        => Task.FromResult(new InitiateMultipartUploadResponse { UploadId = StartUpload(request.Key) });

    private async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request)
    {
        using var copy = new MemoryStream();
        await request.InputStream.CopyToAsync(copy);
        var upload = OpenUploadFor(request.UploadId);
        var part = Stored(copy.ToArray());
        upload.Parts[request.PartNumber!.Value] = part;
        SentParts.Enqueue(request);
        return new UploadPartResponse { ETag = part.QuotedETag, PartNumber = request.PartNumber, ChecksumCRC32 = "crc" };
    }

    private Task<CompleteMultipartUploadResponse> Complete(CompleteMultipartUploadRequest request)
    {
        var upload = OpenUploadFor(request.UploadId);
        if (request.PartETags.Any(part => part.ChecksumCRC32 is null))
        {
            throw Failure("InvalidRequest", HttpStatusCode.BadRequest);
        }

        if (request.IfNoneMatch == "*" && _objects.ContainsKey(request.Key))
        {
            throw Failure("PreconditionFailed", HttpStatusCode.PreconditionFailed);
        }

        var content = request.PartETags.OrderBy(part => part.PartNumber).SelectMany(part => upload.Parts[part.PartNumber!.Value].Content).ToArray();
        _uploads.TryRemove(request.UploadId, out _);
        var etag = $"\"{ContentTag(content)}-{request.PartETags.Count}\"";
        _objects[request.Key] = new StoredObject(content, etag);
        return Task.FromResult(new CompleteMultipartUploadResponse { ETag = etag });
    }

    private Task<AbortMultipartUploadResponse> Abort(AbortMultipartUploadRequest request)
        => _uploads.TryRemove(request.UploadId, out _)
            ? Task.FromResult(new AbortMultipartUploadResponse())
            : throw Failure("NoSuchUpload", HttpStatusCode.NotFound);

    private Task<ListMultipartUploadsResponse> ListUploads(ListMultipartUploadsRequest request)
    {
        var after = (request.KeyMarker ?? string.Empty) + "/" + (request.UploadIdMarker ?? string.Empty);
        var matching = _uploads
            .Select(entry => (entry.Value.Key, UploadId: entry.Key))
            .Where(upload => upload.Key.StartsWith(request.Prefix, StringComparison.Ordinal)
                && string.CompareOrdinal(upload.Key + "/" + upload.UploadId, after) > 0)
            .OrderBy(upload => upload.Key + "/" + upload.UploadId, StringComparer.Ordinal)
            .ToList();
        var page = matching.Take(ListPageSize).ToList();
        var truncated = matching.Count > ListPageSize;
        return Task.FromResult(new ListMultipartUploadsResponse
        {
            MultipartUploads = [.. page.Select(upload => new MultipartUpload { Key = upload.Key, UploadId = upload.UploadId })],
            IsTruncated = truncated,
            NextKeyMarker = truncated ? page[^1].Key : null,
            NextUploadIdMarker = truncated ? page[^1].UploadId : null,
        });
    }

    private OpenUpload OpenUploadFor(string uploadId)
        => _uploads.TryGetValue(uploadId, out var upload) ? upload : throw Failure("NoSuchUpload", HttpStatusCode.NotFound);

    private static StoredObject Stored(byte[] content) => new(content, $"\"{ContentTag(content)}\"");

    private static string ContentTag(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content))[..32];

    private sealed record StoredObject(byte[] Content, string QuotedETag);

    private sealed record OpenUpload(string Key)
    {
        public ConcurrentDictionary<int, StoredObject> Parts { get; } = new();
    }
}
