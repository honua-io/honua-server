// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Options;

namespace Honua.FileStorage;

// Every part attempt is its own immutable object and assembly writes a new object, so no write replaces
// another and the session rows alone decide which object a session uses. S3 is strongly consistent, but
// nothing here relies on it: objects reach callers only through rows, and listings serve only cleanup,
// which runs again at purge and is backed by the bucket lifecycle rule.
internal sealed partial class AwsS3StagedContentStore : IStagedContentStore
{
    private const string ContentKind = "content";
    private const string AnyExistingObject = "*";
    private const string NoSuchUpload = "NoSuchUpload";
    private const int ListPageSize = 1000;

    // S3 checks every part against this checksum, and completion must name each part's checksum.
    private static readonly ChecksumAlgorithm PartChecksum = ChecksumAlgorithm.CRC32;

    private readonly AwsS3Options _options;
    private readonly IAmazonS3 _client;
    private readonly ILogger<AwsS3StagedContentStore> _logger;
    private readonly string _root;

    public AwsS3StagedContentStore(
        IOptions<CloudStorageOptions> storage, IOptions<StagedUploadOptions> staged, ILogger<AwsS3StagedContentStore> logger)
        : this(storage, staged, logger, client: null)
    {
    }

    internal AwsS3StagedContentStore(
        IOptions<CloudStorageOptions> storage,
        IOptions<StagedUploadOptions> staged,
        ILogger<AwsS3StagedContentStore> logger,
        IAmazonS3? client)
    {
        _options = RequireWorkloadIdentity(AwsS3FileStorage.RequireValidOptions(storage.Value));
        // Refuses a configured maximum that one multipart upload cannot hold, rather than failing mid-upload.
        _ = AwsS3FileStorage.MultipartPartSize(staged.Value.MaxFileBytes);
        _root = $"{AwsS3FileStorage.KeyPrefixOf(_options)}staged-uploads/";
        _logger = logger;
        _client = client ?? AwsS3FileStorage.CreateClient(_options);
    }

    private ServerSideEncryptionMethod? Encryption
        => _options.EnableServerSideEncryption ? ServerSideEncryptionMethod.AES256 : null;

    // The client body cannot be rewound, so the client retries a failed part rather than the S3 client.
    public Task<StagedContentWrite> WritePartAsync(Guid sessionId, StagedPartContent part, CancellationToken cancellationToken = default)
        => GuardAsync(sessionId, async () =>
        {
            var target = new StagedObject(sessionId, S3StagedObjectKey.PartName(part.PartNumber));
            using var content = new StagedContentDigestStream(part.Content, part.SizeBytes);
            var etag = await PutAsync(target, content, part.SizeBytes, cancellationToken).ConfigureAwait(false);
            return Written(target, etag, content);
        }, cancellationToken);

    // Byte i of the file always lands in S3 part i / partSize + 1, whatever the client's part size was.
    public Task<StagedContentWrite> AssembleAsync(
        Guid sessionId, IReadOnlyList<StagedUploadPart> parts, CancellationToken cancellationToken = default)
        => GuardAsync(sessionId, async () =>
        {
            var target = new StagedObject(sessionId, S3StagedObjectKey.NewName(ContentKind));
            var totalBytes = parts.Sum(part => part.SizeBytes);
            await using var joined = new StagedPartSequenceStream(parts, (part, token) => OpenPartAsync(sessionId, part, token));
            using var content = new StagedContentDigestStream(joined, totalBytes);
            var buffer = new byte[AwsS3FileStorage.MultipartPartSize(totalBytes)];
            var filled = await AwsS3FileStorage.ReadPartAsync(content, buffer, cancellationToken).ConfigureAwait(false);
            string? etag;
            if (filled < buffer.Length)
            {
                using var whole = new MemoryStream(buffer, 0, filled, writable: false);
                etag = await PutAsync(target, whole, filled, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                etag = await UploadMultipartAsync(target, content, buffer, cancellationToken).ConfigureAwait(false);
            }

            return Written(target, etag, content);
        }, cancellationToken);

    // The key names the object and the ETag it was written with, so a missing or replaced object is lost content.
    public Task<Stream> OpenReadAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => GuardAsync(
            sessionId, () => OpenStoredAsync(sessionId, storageKey, StagedUploadException.ContentLost, cancellationToken), cancellationToken);

    public Task DeleteAsync(Guid sessionId, string storageKey, CancellationToken cancellationToken = default)
        => GuardAsync(sessionId, async () =>
        {
            var objectKey = ObjectKey(sessionId, S3StagedObjectKey.Parse(storageKey).Name);
            await _client.DeleteObjectAsync(
                new DeleteObjectRequest { BucketName = _options.BucketName, Key = objectKey }, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task DeleteAllExceptAsync(Guid sessionId, string retainedStorageKey, CancellationToken cancellationToken = default)
        => DeleteSessionAsync(sessionId, () => ObjectKey(sessionId, S3StagedObjectKey.Parse(retainedStorageKey).Name), cancellationToken);

    public Task DeleteAllAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => DeleteSessionAsync(sessionId, () => null, cancellationToken);

    // Staged content on AWS is reached through the workload's role only. Keys remain for S3-compatible
    // endpoints, which have no workload identity.
    private static AwsS3Options RequireWorkloadIdentity(AwsS3Options options)
    {
        var hasStaticKeys = !string.IsNullOrWhiteSpace(options.AccessKeyId) || !string.IsNullOrWhiteSpace(options.SecretAccessKey);
        return hasStaticKeys && string.IsNullOrWhiteSpace(options.ServiceUrl)
            ? throw new InvalidOperationException(
                "Staged uploads on AWS S3 use the workload identity. Remove AwsS3.AccessKeyId and AwsS3.SecretAccessKey.")
            : options;
    }

    private async Task<string?> PutAsync(StagedObject target, Stream content, long length, CancellationToken cancellationToken)
    {
        var request = new PutObjectRequest
        {
            BucketName = _options.BucketName,
            Key = ObjectKey(target),
            InputStream = content,
            AutoCloseStream = false,
            IfNoneMatch = AnyExistingObject,
            ServerSideEncryptionMethod = Encryption,
        };
        request.Headers.ContentLength = length;
        return (await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false)).ETag;
    }

    // Parts are sent from a buffer the S3 client can rewind, so its standard retry covers throttling and
    // dropped connections. A failed upload is aborted here, and any the process never got to abort are
    // removed by the session's cleanup.
    private async Task<string?> UploadMultipartAsync(
        StagedObject target, Stream content, byte[] buffer, CancellationToken cancellationToken)
    {
        var objectKey = ObjectKey(target);
        var initiated = await _client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = _options.BucketName,
            Key = objectKey,
            ServerSideEncryptionMethod = Encryption,
            ChecksumAlgorithm = PartChecksum,
        }, cancellationToken).ConfigureAwait(false);
        var upload = new MultipartUpload(objectKey, initiated.UploadId);
        try
        {
            var parts = await UploadPartsAsync(upload, content, buffer, cancellationToken).ConfigureAwait(false);
            return (await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = _options.BucketName,
                Key = upload.ObjectKey,
                UploadId = upload.UploadId,
                PartETags = parts,
                IfNoneMatch = AnyExistingObject,
            }, cancellationToken).ConfigureAwait(false)).ETag;
        }
        catch
        {
            await AbortAfterFailureAsync(target.SessionId, upload).ConfigureAwait(false);
            throw;
        }
    }

    // The buffer arrives full; each pass sends it and refills it until the content ends.
    private async Task<List<PartETag>> UploadPartsAsync(
        MultipartUpload upload, Stream content, byte[] buffer, CancellationToken cancellationToken)
    {
        var uploaded = new List<PartETag>();
        var filled = buffer.Length;
        while (filled > 0)
        {
            using var part = new MemoryStream(buffer, 0, filled, writable: false);
            var partNumber = uploaded.Count + 1;
            var response = await _client.UploadPartAsync(new UploadPartRequest
            {
                BucketName = _options.BucketName,
                Key = upload.ObjectKey,
                UploadId = upload.UploadId,
                PartNumber = partNumber,
                PartSize = filled,
                InputStream = part,
                ChecksumAlgorithm = PartChecksum,
            }, cancellationToken).ConfigureAwait(false);
            uploaded.Add(new PartETag(response, copyChecksums: true) { PartNumber = partNumber });
            filled = await AwsS3FileStorage.ReadPartAsync(content, buffer, cancellationToken).ConfigureAwait(false);
        }

        return uploaded;
    }

    private async Task AbortAfterFailureAsync(Guid sessionId, MultipartUpload upload)
    {
        try
        {
            await AbortUploadAsync(upload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsStorageFailure(exception, CancellationToken.None))
        {
            LogStorageFailure(sessionId, exception);
        }
    }

    private Task<Stream> OpenPartAsync(Guid sessionId, StagedUploadPart part, CancellationToken cancellationToken)
        => OpenStoredAsync(sessionId, part.StorageKey, StagedUploadException.PartLost, cancellationToken);

    private async Task<Stream> OpenStoredAsync(
        Guid sessionId, string storageKey, Func<StagedUploadException> lost, CancellationToken cancellationToken)
    {
        try
        {
            return await OpenAsync(sessionId, S3StagedObjectKey.Parse(storageKey), cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
        {
            LogStorageFailure(sessionId, exception);
            throw lost();
        }
    }

    private async Task<Stream> OpenAsync(Guid sessionId, S3StagedObjectKey key, CancellationToken cancellationToken)
    {
        var response = await _client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _options.BucketName,
            Key = ObjectKey(sessionId, key.Name),
            EtagToMatch = key.QuotedETag,
        }, cancellationToken).ConfigureAwait(false);
        return new ResponseDisposingStream(response.ResponseStream, response);
    }

    // Uploads are aborted before objects are deleted, so an assembly that was still running cannot
    // finish afterwards and leave an object behind.
    private async Task DeleteSessionAsync(Guid sessionId, Func<string?> retainedObjectKey, CancellationToken cancellationToken)
        => await GuardAsync(sessionId, async () =>
        {
            var retained = retainedObjectKey();
            var prefix = SessionPrefix(sessionId);
            await AbortUploadsAsync(prefix, cancellationToken).ConfigureAwait(false);
            await DeleteObjectsAsync(prefix, retained, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);

    private async Task AbortUploadsAsync(string prefix, CancellationToken cancellationToken)
    {
        var request = new ListMultipartUploadsRequest { BucketName = _options.BucketName, Prefix = prefix, MaxUploads = ListPageSize };
        ListMultipartUploadsResponse page;
        do
        {
            page = await _client.ListMultipartUploadsAsync(request, cancellationToken).ConfigureAwait(false);
            foreach (var upload in page.MultipartUploads ?? [])
            {
                await AbortUploadAsync(new MultipartUpload(upload.Key, upload.UploadId), cancellationToken).ConfigureAwait(false);
            }

            request.KeyMarker = page.NextKeyMarker;
            request.UploadIdMarker = page.NextUploadIdMarker;
        }
        while (page.IsTruncated == true);
    }

    private async Task AbortUploadAsync(MultipartUpload upload, CancellationToken cancellationToken)
    {
        try
        {
            await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = _options.BucketName,
                Key = upload.ObjectKey,
                UploadId = upload.UploadId,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception exception) when (exception.ErrorCode == NoSuchUpload)
        {
            // Already completed or aborted elsewhere.
        }
    }

    private async Task DeleteObjectsAsync(string prefix, string? retainedObjectKey, CancellationToken cancellationToken)
    {
        var request = new ListObjectsV2Request { BucketName = _options.BucketName, Prefix = prefix, MaxKeys = ListPageSize };
        ListObjectsV2Response page;
        do
        {
            page = await _client.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            var doomed = (page.S3Objects ?? [])
                .Where(stored => stored.Key != retainedObjectKey)
                .Select(stored => new KeyVersion { Key = stored.Key })
                .ToList();
            if (doomed.Count > 0)
            {
                await _client.DeleteObjectsAsync(
                    new DeleteObjectsRequest { BucketName = _options.BucketName, Objects = doomed, Quiet = true },
                    cancellationToken).ConfigureAwait(false);
            }

            request.ContinuationToken = page.NextContinuationToken;
        }
        while (page.IsTruncated == true);
    }

    private static StagedContentWrite Written(StagedObject target, string? etag, StagedContentDigestStream content)
        => new(S3StagedObjectKey.Written(target.Name, etag).Format(), content.BytesRead, content.Digest());

    private async Task<T> GuardAsync<T>(Guid sessionId, Func<Task<T>> access, CancellationToken cancellationToken)
    {
        try
        {
            return await access().ConfigureAwait(false);
        }
        catch (Exception exception) when (CauseToSurface(exception, cancellationToken) is { } cause)
        {
            ExceptionDispatchInfo.Throw(cause);
            throw;
        }
        catch (Exception exception) when (IsStorageFailure(exception, cancellationToken))
        {
            LogStorageFailure(sessionId, exception);
            throw StagedUploadException.StorageUnavailable();
        }
    }

    // The S3 client wraps whatever fails while it reads a request body, which hides a size mismatch or a
    // client disconnect from the caller.
    private static Exception? CauseToSurface(Exception exception, CancellationToken cancellationToken)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is StagedUploadException or BadHttpRequestException or ConnectionResetException
                || (current is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                return current;
            }
        }

        return null;
    }

    private static bool IsStorageFailure(Exception exception, CancellationToken cancellationToken)
        => exception is AmazonServiceException or AmazonClientException or HttpRequestException or IOException
               or SocketException or TimeoutException
           || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    // S3 messages name the bucket and key, so only the error code and status are logged.
    private void LogStorageFailure(Guid sessionId, Exception exception)
    {
        var status = exception is AmazonServiceException service ? (int)service.StatusCode : 0;
        var failure = exception is AmazonServiceException { ErrorCode: { Length: > 0 } code } ? code : exception.GetType().Name;
        StorageFailed(_logger, sessionId, failure, status);
    }

    private string SessionPrefix(Guid sessionId) => $"{_root}{sessionId:N}/";

    private string ObjectKey(Guid sessionId, string name) => SessionPrefix(sessionId) + name;

    private string ObjectKey(StagedObject target) => ObjectKey(target.SessionId, target.Name);

    [LoggerMessage(EventId = 5660, Level = LogLevel.Warning,
        Message = "Staged upload storage failed for session {SessionId}: {FailureType} (status {StatusCode}).")]
    private static partial void StorageFailed(ILogger logger, Guid sessionId, string failureType, int statusCode);

    private readonly record struct StagedObject(Guid SessionId, string Name);

    private readonly record struct MultipartUpload(string ObjectKey, string UploadId);
}
