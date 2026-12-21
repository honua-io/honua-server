// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.IO;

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
        using var download = await OpenRangeAsync(bucket, key, offset, length, expectedETag, cancellationToken)
            .ConfigureAwait(false);
        var options = new BoundedRangeReadOptions(length, download.Details.ContentLength, "Azure blob");
        using var ms = await CloudRangeReadHelper
            .ReadBoundedAsync(download.Content, options, cancellationToken)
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
        // Disposing the content stream alone does not release the HTTP response held by the download result.
        var download = await OpenRangeAsync(bucket, key, offset, length, expectedETag, cancellationToken).ConfigureAwait(false);
        return CloudRangeReadHelper.LimitStream(
            new BlobDownloadStream(download),
            new BoundedRangeReadOptions(length, download.Details.ContentLength, "Azure blob"));
    }

    private async Task<BlobDownloadStreamingResult> OpenRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        CloudRangeReadHelper.ValidateRange(offset, length);
        var blobClient = _serviceClient.GetBlobContainerClient(bucket).GetBlobClient(key);
        var options = new BlobDownloadOptions
        {
            Range = new HttpRange(offset, length),
            Conditions = expectedETag is null
                ? null
                : new BlobRequestConditions { IfMatch = new ETag(expectedETag) },
        };

        try
        {
            var response = await blobClient.DownloadStreamingAsync(options, cancellationToken).ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob '{key}' was not found in container '{bucket}'.", ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            throw new CloudFileRevisionChangedException();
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
