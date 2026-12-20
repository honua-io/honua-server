// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.FileStorage;

internal sealed class AzureBlobRangeReader : ICloudRangeReader
{
    private readonly BlobServiceClient _serviceClient;

    public AzureBlobRangeReader(BlobServiceClient serviceClient)
    {
        _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
    }

    public CloudStorageProvider Provider => CloudStorageProvider.AzureBlob;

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
        var range = ValidateRange(offset, length);
        var blobClient = _serviceClient.GetBlobContainerClient(bucket).GetBlobClient(key);

        Azure.Response<BlobDownloadStreamingResult> response;
        try
        {
            response = await blobClient.DownloadStreamingAsync(
                new BlobDownloadOptions
                {
                    Range = range,
                    Conditions = string.IsNullOrWhiteSpace(expectedETag)
                        ? null
                        : new BlobRequestConditions { IfMatch = new ETag(expectedETag) },
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob '{key}' was not found in container '{bucket}'.", ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            throw new CloudFileRevisionChangedException();
        }
        using var download = response.Value;
        return await ReadStreamBytesAsync(download, length, cancellationToken).ConfigureAwait(false);
    }

    private static HttpRange ValidateRange(long offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        if (offset > long.MaxValue - (length - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Range offset and length overflow Int64.");
        }

        return new HttpRange(offset, length);
    }

    private static async Task<byte[]> ReadStreamBytesAsync(
        BlobDownloadStreamingResult download,
        int maxLength,
        CancellationToken cancellationToken)
    {
        var initialCapacity = download.Details.ContentLength is > 0 and <= int.MaxValue
            ? (int)Math.Min(download.Details.ContentLength, maxLength)
            : Math.Min(maxLength, 65536);
        using var ms = new MemoryStream(initialCapacity);
        var buffer = new byte[Math.Min(8192, maxLength)];
        var total = 0;
        while (true)
        {
            var read = await download.Content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return ms.ToArray();
            }

            if (read > maxLength - total)
            {
                throw new InvalidDataException("Azure blob range response exceeded the requested length.");
            }

            ms.Write(buffer, 0, read);
            total += read;
        }
    }

    public async Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        var range = ValidateRange(offset, length);
        var blobClient = _serviceClient.GetBlobContainerClient(bucket).GetBlobClient(key);

        try
        {
            var response = await blobClient.DownloadStreamingAsync(
                new BlobDownloadOptions { Range = range },
                cancellationToken).ConfigureAwait(false);

            // Wrap the streaming result so disposing the returned stream also disposes the
            // owning BlobDownloadStreamingResult. Disposing the content stream alone does NOT
            // release the underlying HTTP response/network resources held by the result.
            return new BlobDownloadStream(response.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob '{key}' was not found in container '{bucket}'.", ex);
        }
    }

    public async Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        var blobClient = _serviceClient.GetBlobContainerClient(bucket).GetBlobClient(key);
        try
        {
            var properties = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return properties.Value.ContentLength;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob '{key}' was not found in container '{bucket}'.", ex);
        }
    }

    public async Task<CloudObjectMetadata> GetObjectMetadataAsync(
        string bucket,
        string key,
        CancellationToken cancellationToken = default)
    {
        var blobClient = _serviceClient.GetBlobContainerClient(bucket).GetBlobClient(key);
        Azure.Response<BlobProperties> response;
        try
        {
            response = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob '{key}' was not found in container '{bucket}'.", ex);
        }

        var properties = response.Value;
        return new CloudObjectMetadata
        {
            SizeBytes = properties.ContentLength,
            Version = properties.VersionId,
            ETag = properties.ETag.ToString(),
            MediaType = properties.ContentType,
        };
    }
}
