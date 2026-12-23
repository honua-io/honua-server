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

internal sealed class AzureBlobRangeReader : BoundedCloudRangeReader
{
    private readonly BlobServiceClient _serviceClient;

    public AzureBlobRangeReader(BlobServiceClient serviceClient)
    {
        _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
    }

    public override CloudStorageProvider Provider => CloudStorageProvider.AzureBlob;

    protected override string ProviderLabel => "Azure blob";

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The returned body owns the provider response and disposes it.")]
    protected override async Task<OpenedCloudRange> OpenRangeAsync(CloudObjectRange range, CancellationToken cancellationToken)
    {
        // Disposing the content stream alone does not release the HTTP response held by the download result.
        var response = await SendRangeRequestAsync(range, cancellationToken).ConfigureAwait(false);
        return new OpenedCloudRange(new BlobDownloadStream(response), response.Details.ContentLength);
    }

    private async Task<BlobDownloadStreamingResult> SendRangeRequestAsync(CloudObjectRange range, CancellationToken cancellationToken)
    {
        CloudRangeReadHelper.ValidateRange(range.Offset, range.Length);
        var blobClient = _serviceClient.GetBlobContainerClient(range.Bucket).GetBlobClient(range.Key);
        var options = new BlobDownloadOptions
        {
            Range = new HttpRange(range.Offset, range.Length),
            Conditions = range.ExpectedETag is null
                ? null
                : new BlobRequestConditions { IfMatch = new ETag(range.ExpectedETag) },
        };

        try
        {
            var response = await blobClient.DownloadStreamingAsync(options, cancellationToken).ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob '{range.Key}' was not found in container '{range.Bucket}'.", ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            throw new CloudFileRevisionChangedException();
        }
    }

    public override async Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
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

    public override async Task<CloudObjectMetadata> GetObjectMetadataAsync(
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
