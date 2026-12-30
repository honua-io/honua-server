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

internal sealed class AwsS3RangeReader : BoundedCloudRangeReader
{
    private readonly IAmazonS3 _client;

    public AwsS3RangeReader(IAmazonS3 client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public override CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

    protected override string ProviderLabel => "S3";

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The returned body owns the provider response and disposes it.")]
    protected override async Task<OpenedCloudRange> OpenRangeAsync(CloudObjectRange range, CancellationToken cancellationToken)
    {
        var response = await SendRangeRequestAsync(range, cancellationToken).ConfigureAwait(false);
        return new OpenedCloudRange(new ResponseDisposingStream(response.ResponseStream, response), response.ContentLength);
    }

    private async Task<GetObjectResponse> SendRangeRequestAsync(CloudObjectRange range, CancellationToken cancellationToken)
    {
        var request = new GetObjectRequest
        {
            BucketName = range.Bucket,
            Key = range.Key,
            ByteRange = new ByteRange(range.Offset, CloudRangeReadHelper.ValidateRange(range.Offset, range.Length)),
            EtagToMatch = range.ExpectedETag,
        };

        try
        {
            return await AwsS3TransientErrors.ExecuteAsync(
                () => _client.GetObjectAsync(request, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new CloudFileRevisionChangedException();
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{range.Key}' was not found in bucket '{range.Bucket}'.", ex);
        }
    }

    public override async Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var metadata = await AwsS3TransientErrors.ExecuteAsync(
                () => _client.GetObjectMetadataAsync(bucket, key, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            return metadata.ContentLength;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"S3 object '{key}' was not found in bucket '{bucket}'.", ex);
        }
    }

    public override async Task<CloudObjectMetadata> GetObjectMetadataAsync(
        string bucket,
        string key,
        CancellationToken cancellationToken = default)
    {
        GetObjectMetadataResponse metadata;
        try
        {
            metadata = await AwsS3TransientErrors.ExecuteAsync(
                () => _client.GetObjectMetadataAsync(bucket, key, cancellationToken),
                cancellationToken).ConfigureAwait(false);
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
