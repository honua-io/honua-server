// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.IO;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresStagedRasterLoader
{
    private async Task<StagedRangeSource> OpenRangeSourceAsync(
        StagedRasterPostgisLoadRequest request,
        CancellationToken cancellationToken)
    {
        var matchingCloud = CloudRangeReaders.FirstOrDefault(r => r.Provider == request.Descriptor.Provider);
        if (matchingCloud is not null)
        {
            return new StagedRangeSource
            {
                Reader = matchingCloud,
                Bucket = request.Descriptor.StoreReference,
                Key = request.Descriptor.ObjectKey,
            };
        }

        var stream = await request.OutputStore.OpenReadAsync(request.Descriptor.ObjectKey, cancellationToken).ConfigureAwait(false)
            ?? throw new StagedRasterImportException(
                StagedRasterImportErrorKind.NotFound,
                $"Staged raster object '{request.Descriptor.ObjectKey}' is unavailable.");
        if (stream.CanSeek)
        {
            var reader = new SeekableStreamRangeReader(stream, request.Descriptor.Provider);
            return new StagedRangeSource
            {
                Reader = reader,
                Bucket = request.Descriptor.StoreReference,
                Key = request.Descriptor.ObjectKey,
                OwnedStream = stream,
                OwnedDisposable = reader,
            };
        }

        return await OpenTempBackedRangeSourceAsync(stream, request.Descriptor, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StagedRangeSource> OpenTempBackedRangeSourceAsync(
        Stream source,
        StagedObjectRasterOutputDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Join(Path.GetTempPath(), $"honua-staged-pg-{Guid.NewGuid():N}.tif");
        FileStream? tempStream = null;
        try
        {
            tempStream = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyToAsync(tempStream, 81920, cancellationToken).ConfigureAwait(false);
            }

            tempStream.Position = 0;
            var reader = new SeekableStreamRangeReader(tempStream, descriptor.Provider);
            var owned = tempStream;
            tempStream = null;
            return new StagedRangeSource
            {
                Reader = reader,
                Bucket = descriptor.StoreReference,
                Key = descriptor.ObjectKey,
                OwnedStream = owned,
                OwnedDisposable = reader,
            };
        }
        finally
        {
            if (tempStream is not null)
            {
                await tempStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class StagedRangeSource : IAsyncDisposable
    {
        public required ICloudRangeReader Reader { get; init; }
        public required string Bucket { get; init; }
        public required string Key { get; init; }
        public Stream? OwnedStream { get; init; }
        public SeekableStreamRangeReader? OwnedDisposable { get; init; }

        public async ValueTask DisposeAsync()
        {
            OwnedDisposable?.Dispose();
            if (OwnedStream is not null)
            {
                await OwnedStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class SeekableStreamRangeReader(Stream stream, CloudStorageProvider provider) : BoundedCloudRangeReader, IDisposable
    {
        private readonly SemaphoreSlim _lock = new(1, 1);

        public override CloudStorageProvider Provider { get; } = provider;

        protected override string ProviderLabel => "staged-stream";

        public void Dispose() => _lock.Dispose();

        public override Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(stream.Length);

        public override Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new CloudObjectMetadata { SizeBytes = stream.Length, ETag = "staged-immutable", MediaType = "image/tiff" });

        protected override async Task<OpenedCloudRange> OpenRangeAsync(CloudObjectRange range, CancellationToken cancellationToken)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (range.Offset < 0 || range.Offset >= stream.Length)
                {
                    return new OpenedCloudRange(new MemoryStream([], writable: false), 0);
                }

                stream.Position = range.Offset;
                var toRead = (int)Math.Min(range.Length, stream.Length - range.Offset);
                var buffer = new byte[toRead];
                var read = 0;
                while (read < toRead)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), cancellationToken).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                }

                return new OpenedCloudRange(new MemoryStream(buffer, 0, read, writable: false), read);
            }
            finally
            {
                _lock.Release();
            }
        }
    }
}
