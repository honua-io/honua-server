// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.S3;
using Amazon.S3.Model;
using System.Net;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.IO;

namespace Honua.FileStorage;

internal sealed class AwsS3RangeReader : ICloudRangeReader
{
    private readonly IAmazonS3 _client;

    public AwsS3RangeReader(IAmazonS3 client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

    public Task<byte[]> ReadRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
        => ReadRangeCoreAsync(bucket, key, offset, length, expectedETag: null, cancellationToken);

    public Task<byte[]> ReadRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string expectedETag,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        return ReadRangeCoreAsync(bucket, key, offset, length, expectedETag, cancellationToken);
    }

    private async Task<byte[]> ReadRangeCoreAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        using var response = await OpenRangeAsync(bucket, key, offset, length, expectedETag, cancellationToken)
            .ConfigureAwait(false);
        var options = new BoundedRangeReadOptions(length, response.ContentLength, "S3");
        using var ms = await CloudRangeReadHelper
            .ReadBoundedAsync(response.ResponseStream, options, cancellationToken)
            .ConfigureAwait(false);
        return ms.ToArray();
    }

    public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        => ReadRangeStreamCoreAsync(bucket, key, offset, length, expectedETag: null, cancellationToken);

    public Task<Stream> ReadRangeStreamAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string expectedETag,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedETag);
        return ReadRangeStreamCoreAsync(bucket, key, offset, length, expectedETag, cancellationToken);
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The returned stream owns the provider response and disposes it.")]
    private async Task<Stream> ReadRangeStreamCoreAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        var response = await OpenRangeAsync(bucket, key, offset, length, expectedETag, cancellationToken)
            .ConfigureAwait(false);
        return CloudRangeReadHelper.LimitStream(
            new ResponseDisposingStream(response.ResponseStream, response),
            new BoundedRangeReadOptions(length, response.ContentLength, "S3"));
    }

    private async Task<GetObjectResponse> OpenRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        var request = new GetObjectRequest
        {
            BucketName = bucket,
            Key = key,
            ByteRange = new ByteRange(offset, CloudRangeReadHelper.ValidateRange(offset, length)),
            EtagToMatch = expectedETag,
        };

        try
        {
            return await _client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new CloudFileRevisionChangedException();
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{key}' was not found in bucket '{bucket}'.", ex);
        }
    }

    public async Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var metadata = await _client.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
            return metadata.ContentLength;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{key}' was not found in bucket '{bucket}'.", ex);
        }
    }

    public async Task<CloudObjectMetadata> GetObjectMetadataAsync(
        string bucket,
        string key,
        CancellationToken cancellationToken = default)
    {
        GetObjectMetadataResponse metadata;
        try
        {
            metadata = await _client.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{key}' was not found in bucket '{bucket}'.", ex);
        }

        var checksum = NormalizeSha256(metadata.ChecksumSHA256);
        return new CloudObjectMetadata
        {
            SizeBytes = metadata.ContentLength,
            Version = metadata.VersionId,
            ETag = metadata.ETag,
            MediaType = metadata.Headers.ContentType,
            ChecksumAlgorithm = checksum is null ? null : "sha256",
            ChecksumValue = checksum,
        };
    }

    private static string? NormalizeSha256(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return null;
        }

        var trimmed = sha256.Trim();
        Span<byte> decoded = stackalloc byte[64];
        if (Convert.TryFromBase64String(trimmed, decoded, out var bytesWritten) && bytesWritten == 32)
        {
            return Convert.ToHexString(decoded[..bytesWritten]);
        }

        // AWS S3 multipart uploads return composite checksums in "<base64>-<partCount>" form,
        // which is not a full-object raw Base64 SHA-256 digest. Return null instead of throwing
        // FormatException so metadata reads on large multipart COGs/scenes succeed cleanly.
        return null;
    }

    private static bool IsNotFound(AmazonS3Exception exception)
        => exception.StatusCode == HttpStatusCode.NotFound
           || string.Equals(exception.ErrorCode, "NoSuchKey", StringComparison.Ordinal);
}
