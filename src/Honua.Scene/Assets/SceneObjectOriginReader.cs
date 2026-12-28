// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Scene.Assets;

internal sealed partial class SceneObjectOriginReader : ISceneObjectOriginReader
{
    private const int FileStreamBufferSize = 81_920;

    private readonly ICloudFileStorage? _storage;
    private readonly ICloudRangeReader? _rangeReader;
    private readonly string? _bucket;
    private readonly SceneObjectOriginOptions _options;
    private readonly ILogger<SceneObjectOriginReader> _logger;

    public SceneObjectOriginReader(
        IOptions<SceneObjectOriginOptions> options,
        ILogger<SceneObjectOriginReader> logger,
        ICloudFileStorage? storage = null,
        IEnumerable<ICloudRangeReader>? rangeReaders = null,
        IOptions<CloudStorageOptions>? storageOptions = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _storage = storage;
        _rangeReader = storage is null ? null : rangeReaders?.FirstOrDefault(reader => reader.Provider == storage.Provider);
        _bucket = storage?.Provider switch
        {
            CloudStorageProvider.AwsS3 => storageOptions?.Value.AwsS3?.BucketName,
            CloudStorageProvider.AzureBlob => storageOptions?.Value.AzureBlob?.ContainerName,
            _ => null
        };
    }

    // Every replica shares a remote object store, so a published scene's local files are at best a copy of it.
    public bool IsObjectStoreAuthoritative(SceneDataset scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return HasStoredObjects(scene)
            && _storage.Provider is CloudStorageProvider.AwsS3 or CloudStorageProvider.AzureBlob;
    }

    public async Task<SceneObjectAssetMetadata?> GetMetadataAsync(
        SceneDataset scene,
        string relativeAssetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scene);

        if (!SceneAssetResolver.IsSafeRelativePath(relativeAssetPath))
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(
                IsObjectStoreAuthoritative(scene) ? SceneOriginKind.ObjectStore : SceneOriginKind.Local,
                SceneOriginOperation.Metadata,
                SceneOriginOutcome.Invalid));
            return null;
        }

        if (!IsObjectStoreAuthoritative(scene)
            && SceneAssetResolver.TryResolve(scene, relativeAssetPath, out var local, out _))
        {
            SceneDeliveryMetrics.RecordOriginRequest(
                new SceneOriginEvent(SceneOriginKind.Local, SceneOriginOperation.Metadata, SceneOriginOutcome.Ok));
            return BuildLocalMetadata(relativeAssetPath, local);
        }

        if (!HasStoredObjects(scene))
        {
            SceneDeliveryMetrics.RecordOriginRequest(
                new SceneOriginEvent(SceneOriginKind.Local, SceneOriginOperation.Metadata, SceneOriginOutcome.NotFound));
            return null;
        }

        return await GetCloudMetadataAsync(scene, relativeAssetPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SceneObjectAssetMetadata?> GetCloudMetadataAsync(
        SceneDataset scene,
        string relativeAssetPath,
        CancellationToken cancellationToken)
    {
        CloudFile? cloudFile;
        try
        {
            cloudFile = await _storage!
                .GetMetadataAsync(SceneAssetHydration.BuildObjectKey(scene.AssetStoragePrefix!, relativeAssetPath), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SceneDeliveryMetrics.RecordOriginRequest(
                new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.Metadata, SceneOriginOutcome.Error));
            throw;
        }

        SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(
            SceneOriginKind.ObjectStore,
            SceneOriginOperation.Metadata,
            cloudFile is null ? SceneOriginOutcome.NotFound : SceneOriginOutcome.Ok));
        return cloudFile is null ? null : BuildCloudMetadata(relativeAssetPath, cloudFile);
    }

    public async Task<SceneObjectAssetReadResult> OpenReadAsync(
        SceneDataset scene,
        SceneObjectAssetMetadata metadata,
        SceneByteRange? range = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(metadata);

        var origin = metadata.FromObjectStorage ? SceneOriginKind.ObjectStore : SceneOriginKind.Local;
        var operation = range.HasValue ? SceneOriginOperation.RangeRead : SceneOriginOperation.Read;

        if (!SceneAssetResolver.IsSafeRelativePath(metadata.RelativePath))
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(origin, operation, SceneOriginOutcome.Invalid));
            return SceneObjectAssetReadResult.InvalidPath("Invalid scene asset path.");
        }

        if (RefuseUnreadableRange(metadata, range) is { } rejected)
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(origin, operation, SceneOriginOutcome.Invalid));
            return rejected;
        }

        var slice = range is { } requested
            ? new SceneByteRange(requested.Start, Math.Min(requested.Length, metadata.ContentLength - requested.Start))
            : (SceneByteRange?)null;
        if (!metadata.FromObjectStorage)
        {
            return OpenLocalAsset(scene, metadata, slice);
        }

        return await OpenObjectAsync(new ObjectReadRequest(scene, metadata, slice), cancellationToken).ConfigureAwait(false);
    }

    private static SceneObjectAssetReadResult OpenLocalAsset(
        SceneDataset scene,
        SceneObjectAssetMetadata metadata,
        SceneByteRange? slice)
    {
        var operation = slice.HasValue ? SceneOriginOperation.RangeRead : SceneOriginOperation.Read;
        if (!SceneAssetResolver.TryResolve(scene, metadata.RelativePath, out var local, out var error))
        {
            var outcome = error is SceneAssetResolutionError.OutsideRoot ? SceneOriginOutcome.Invalid : SceneOriginOutcome.NotFound;
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.Local, operation, outcome));
            return error is SceneAssetResolutionError.OutsideRoot
                ? SceneObjectAssetReadResult.OutsideRoot("Scene asset path escapes asset root.")
                : SceneObjectAssetReadResult.NotFound();
        }

        if (BuildLocalMetadata(metadata.RelativePath, local).ETag != metadata.ETag)
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.Local, operation, SceneOriginOutcome.RevisionChanged));
            return SceneObjectAssetReadResult.RevisionChanged();
        }

        var file = new FileStream(
            local.File.FullName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileStreamBufferSize,
            FileOptions.Asynchronous | (slice.HasValue ? FileOptions.RandomAccess : FileOptions.SequentialScan));
        file.Seek(slice?.Start ?? 0, SeekOrigin.Begin);
        var okEvent = new SceneOriginEvent(SceneOriginKind.Local, operation, SceneOriginOutcome.Ok);
        SceneDeliveryMetrics.RecordOriginRequest(okEvent);
        return CreateBoundedResult(new BoundedReadInput(metadata, file, slice), okEvent);
    }

    private async Task<SceneObjectAssetReadResult> OpenObjectAsync(
        ObjectReadRequest request,
        CancellationToken cancellationToken)
    {
        var operation = request.Slice.HasValue ? SceneOriginOperation.RangeRead : SceneOriginOperation.Read;
        if (!HasStoredObjects(request.Scene))
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.NotFound));
            return SceneObjectAssetReadResult.NotFound();
        }

        if (string.IsNullOrWhiteSpace(request.Metadata.StorageETag))
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.RevisionChanged));
            return SceneObjectAssetReadResult.RevisionChanged();
        }

        return await OpenPinnedObjectResultAsync(request, operation, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SceneObjectAssetReadResult> OpenPinnedObjectResultAsync(
        ObjectReadRequest request,
        SceneOriginOperation operation,
        CancellationToken cancellationToken)
    {
        try
        {
            var objectKey = SceneAssetHydration.BuildObjectKey(request.Scene.AssetStoragePrefix!, request.Metadata.RelativePath);
            var content = await OpenPinnedStreamAsync(new PinnedObjectRead(objectKey, request.Metadata.StorageETag!, request.Slice), cancellationToken)
                .ConfigureAwait(false);
            if (!await TrySeekDownloadAsync(content, request.Slice, cancellationToken).ConfigureAwait(false))
            {
                await content.DisposeAsync().ConfigureAwait(false);
                SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.Invalid));
                return SeekCeilingExceeded(request.Metadata);
            }

            Log.StreamingObject(_logger, request.Scene.Id, request.Metadata.RelativePath, request.Slice?.Start ?? 0, request.Slice?.Length ?? request.Metadata.ContentLength);
            var okEvent = new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.Ok);
            SceneDeliveryMetrics.RecordOriginRequest(okEvent);
            return CreateBoundedResult(new BoundedReadInput(request.Metadata, content, request.Slice), okEvent);
        }
        catch (CloudFileRevisionChangedException)
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.RevisionChanged));
            return SceneObjectAssetReadResult.RevisionChanged();
        }
        catch (FileNotFoundException)
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.NotFound));
            return SceneObjectAssetReadResult.NotFound();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SceneDeliveryMetrics.RecordOriginRequest(new SceneOriginEvent(SceneOriginKind.ObjectStore, operation, SceneOriginOutcome.Error));
            throw;
        }
    }

    private readonly record struct ObjectReadRequest(SceneDataset Scene, SceneObjectAssetMetadata Metadata, SceneByteRange? Slice);

    private readonly record struct BoundedReadInput(SceneObjectAssetMetadata Metadata, Stream Content, SceneByteRange? Slice);

    // The stored object a read is pinned to: its key, the revision it must still be, and the bytes wanted.
    private sealed record PinnedObjectRead(string ObjectKey, string StorageETag, SceneByteRange? Slice);

    // A missing object surfaces as FileNotFoundException, like a range read of one.
    private async Task<Stream> OpenPinnedStreamAsync(PinnedObjectRead read, CancellationToken cancellationToken)
    {
        if (read.Slice is { } range && CanReadRanges)
        {
            var pinned = new CloudObjectRange
            {
                Bucket = _bucket,
                Key = read.ObjectKey,
                Offset = range.Start,
                Length = (int)range.Length,
                ExpectedETag = read.StorageETag,
            };
            return await _rangeReader.ReadPinnedRangeStreamAsync(pinned, cancellationToken).ConfigureAwait(false);
        }

        return await _storage!.DownloadIfMatchAsync(read.ObjectKey, read.StorageETag, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The scene object is not in storage.", read.ObjectKey);
    }

    private SceneObjectAssetReadResult SeekCeilingExceeded(SceneObjectAssetMetadata metadata)
        => SceneObjectAssetReadResult.ByteBudgetExceeded(
            metadata,
            string.Create(CultureInfo.InvariantCulture,
                $"Without a range reader at most {_options.RangeReadCeilingBytes} bytes are read through to reach a range."));

    // A download starts at byte zero, and a stream that cannot seek is read through only up to the range ceiling.
    private async Task<bool> TrySeekDownloadAsync(Stream content, SceneByteRange? slice, CancellationToken cancellationToken)
    {
        if (slice is not { Start: > 0 } range || CanReadRanges)
        {
            return true;
        }

        if (!content.CanSeek && range.Start > _options.RangeReadCeilingBytes)
        {
            return false;
        }

        try
        {
            await MoveToAsync(content, range.Start, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await content.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task MoveToAsync(Stream content, long bytesToSkip, CancellationToken cancellationToken)
    {
        if (content.CanSeek)
        {
            content.Seek(bytesToSkip, SeekOrigin.Begin);
            return;
        }

        var skipEvent = new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.RangeRead, SceneOriginOutcome.Ok);
        var buffer = new byte[(int)Math.Min(bytesToSkip, FileStreamBufferSize)];
        while (bytesToSkip > 0)
        {
            var next = buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytesToSkip));
            await content.ReadExactlyAsync(next, cancellationToken).ConfigureAwait(false);
            SceneDeliveryMetrics.RecordOriginBytes(skipEvent, next.Length);
            bytesToSkip -= next.Length;
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Stream ownership transfers to the returned SceneObjectAssetReadResult, which disposes it.")]
    private static SceneObjectAssetReadResult CreateBoundedResult(BoundedReadInput input, SceneOriginEvent originEvent)
        => SceneObjectAssetReadResult.Found(
            input.Metadata,
            new BoundedSliceStream(
                input.Content,
                input.Slice?.Length ?? input.Metadata.ContentLength,
                bytesRead => SceneDeliveryMetrics.RecordOriginBytes(originEvent, bytesRead)),
            input.Slice?.Start,
            input.Slice?.End);

    private SceneObjectAssetReadResult? RefuseUnreadableRange(SceneObjectAssetMetadata metadata, SceneByteRange? range)
    {
        if (range is not { } slice)
        {
            return null;
        }

        if (slice.Start >= metadata.ContentLength)
        {
            return SceneObjectAssetReadResult.RangeUnsatisfiable(metadata, "Requested byte range is outside asset bounds.");
        }

        var effectiveLength = Math.Min(slice.Length, metadata.ContentLength - slice.Start);
        return effectiveLength <= _options.RangeReadCeilingBytes
            ? null
            : SceneObjectAssetReadResult.ByteBudgetExceeded(
                metadata,
                string.Create(CultureInfo.InvariantCulture,
                    $"Requested byte range ({effectiveLength} bytes) exceeds the {_options.RangeReadCeilingBytes}-byte range ceiling."));
    }

    [MemberNotNullWhen(true, nameof(_rangeReader), nameof(_bucket))]
    private bool CanReadRanges => _rangeReader is not null && !string.IsNullOrWhiteSpace(_bucket);

    [MemberNotNullWhen(true, nameof(_storage))]
    private bool HasStoredObjects(SceneDataset scene)
        => _storage is not null && !string.IsNullOrWhiteSpace(scene.AssetStoragePrefix);

    private static SceneObjectAssetMetadata BuildLocalMetadata(string relativeAssetPath, ResolvedSceneAsset local)
        => new()
        {
            RelativePath = relativeAssetPath,
            ContentType = local.ContentType,
            ContentLength = local.File.Length,
            ETag = $"\"{local.File.LastWriteTimeUtc.Ticks:X16}-{local.File.Length:X16}\"",
            LastModifiedUtc = local.File.LastWriteTimeUtc,
            FromObjectStorage = false
        };

    private static SceneObjectAssetMetadata BuildCloudMetadata(string relativeAssetPath, CloudFile cloudFile)
        => new()
        {
            RelativePath = relativeAssetPath,
            ContentType = SceneContentTypes.Resolve(relativeAssetPath),
            ContentLength = cloudFile.SizeBytes,
            ETag = NormalizeETag(cloudFile),
            LastModifiedUtc = cloudFile.UploadedAt,
            FromObjectStorage = true,
            StorageETag = cloudFile.ETag
        };

    private static string NormalizeETag(CloudFile cloudFile)
    {
        if (string.IsNullOrWhiteSpace(cloudFile.ETag))
        {
            return $"\"{cloudFile.UploadedAt.Ticks:X16}-{cloudFile.SizeBytes:X16}\"";
        }

        var trimmed = cloudFile.ETag.Trim();
        return trimmed.StartsWith('"') && trimmed.EndsWith('"') ? trimmed : $"\"{trimmed}\"";
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 8464, Level = LogLevel.Debug,
            Message = "Streaming scene asset {SceneId}/{AssetPath} from the object origin (offset={Offset}, length={Length}).")]
        public static partial void StreamingObject(ILogger logger, string sceneId, string assetPath, long offset, long length);
    }
}
