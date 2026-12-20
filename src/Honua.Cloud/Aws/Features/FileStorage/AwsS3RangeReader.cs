// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.S3;
using Amazon.S3.Model;
using System.Net;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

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
        var byteRange = ValidateByteRange(offset, length);
        var request = new GetObjectRequest
        {
            BucketName = bucket,
            Key = key,
            ByteRange = byteRange,
            EtagToMatch = expectedETag,
        };

        GetObjectResponse response;
        try
        {
            response = await _client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
        {
            throw new CloudFileRevisionChangedException();
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{key}' was not found in bucket '{bucket}'.", ex);
        }

        using (response)
        {
            using var ms = await ReadBoundedAsync(response, length, cancellationToken).ConfigureAwait(false);
            return ms.ToArray();
        }
    }

    public async Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        var byteRange = ValidateByteRange(offset, length);
        var request = new GetObjectRequest
        {
            BucketName = bucket,
            Key = key,
            ByteRange = byteRange
        };

        GetObjectResponse response;
        try
        {
            response = await _client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{key}' was not found in bucket '{bucket}'.", ex);
        }

        using (response)
        {
            var ms = await ReadBoundedAsync(response, length, cancellationToken).ConfigureAwait(false);
            ms.Position = 0;
            return ms;
        }
    }

    private static ByteRange ValidateByteRange(long offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        if (offset > long.MaxValue - (length - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Range offset and length overflow Int64.");
        }

        return new ByteRange(offset, offset + length - 1);
    }

    private static async Task<MemoryStream> ReadBoundedAsync(
        GetObjectResponse response,
        int maxLength,
        CancellationToken cancellationToken)
    {
        var initialCapacity = response.ContentLength is > 0 and <= int.MaxValue
            ? (int)Math.Min(response.ContentLength, maxLength)
            : Math.Min(maxLength, 65536);
        var ms = new MemoryStream(initialCapacity);
        try
        {
            var buffer = new byte[Math.Min(8192, maxLength)];
            var total = 0;
            while (true)
            {
                var read = await response.ResponseStream
                    .ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    return ms;
                }

                if (read > maxLength - total)
                {
                    throw new InvalidDataException("S3 range response exceeded the requested length.");
                }

                ms.Write(buffer, 0, read);
                total += read;
            }
        }
        catch
        {
            ms.Dispose();
            throw;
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
