// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Worker.Gdal.Execution;

// Reports the bytes, time and faults of each artifact-store operation to the running dispatch.
internal sealed class MeasuredOutputObjectStore(IGeoprocessingOutputObjectStore inner) : IGeoprocessingOutputObjectStore
{
    public CloudStorageProvider Provider => inner.Provider;

    public string StoreReference => inner.StoreReference;

    public async Task<RasterContentIdentity> WriteAsync(
        string objectKey, Stream content, string mediaType, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var written = 0L;
        var failures = 0;
        try
        {
            var identity = await inner.WriteAsync(objectKey, content, mediaType, cancellationToken).ConfigureAwait(false);
            written = identity.SizeBytes;
            return identity;
        }
        catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
        {
            failures = 1;
            throw;
        }
        finally
        {
            RasterExecutionRecorder.Current?.ObserveArtifactWrite(
                new ArtifactIoTally(written, Requests: 1, failures, Stopwatch.GetElapsedTime(started).TotalSeconds));
        }
    }

    public async Task<Stream?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var stream = await MeasureReadAsync(
            () => inner.OpenReadAsync(objectKey, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        RasterExecutionRecorder.Current?.ObserveCacheBypass();
        return new MeasuredReadStream(stream);
    }

    public Task<bool> TryAcquireReadLeaseAsync(
        string objectKey, TimeSpan duration, CancellationToken cancellationToken = default)
        => MeasureReadAsync(() => inner.TryAcquireReadLeaseAsync(objectKey, duration, cancellationToken), cancellationToken);

    public Task<GeoprocessingStagedObjectInfo?> GetInfoAsync(string objectKey, CancellationToken cancellationToken = default)
        => inner.GetInfoAsync(objectKey, cancellationToken);

    public IAsyncEnumerable<GeoprocessingStagedObjectInfo> ListAsync(
        string keyPrefix, CancellationToken cancellationToken = default)
        => inner.ListAsync(keyPrefix, cancellationToken);

    public Task<bool> DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        => inner.DeleteAsync(objectKey, cancellationToken);

    public Task<bool> HasActiveReadLeaseAsync(string objectKey, CancellationToken cancellationToken = default)
        => inner.HasActiveReadLeaseAsync(objectKey, cancellationToken);

    public Task<GeoprocessingRetentionHoldResult> SetRetentionHoldAsync(
        string objectKey, CancellationToken cancellationToken = default)
        => inner.SetRetentionHoldAsync(objectKey, cancellationToken);

    public Task ReleaseRetentionHoldAsync(string objectKey, CancellationToken cancellationToken = default)
        => inner.ReleaseRetentionHoldAsync(objectKey, cancellationToken);

    public Task<bool> HasRetentionHoldAsync(string objectKey, CancellationToken cancellationToken = default)
        => inner.HasRetentionHoldAsync(objectKey, cancellationToken);

    private static async Task<T> MeasureReadAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var failures = 0;
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
        {
            failures = 1;
            throw;
        }
        finally
        {
            RasterExecutionRecorder.Current?.ObserveArtifactRead(
                new ArtifactIoTally(Bytes: 0, Requests: 1, failures, Stopwatch.GetElapsedTime(started).TotalSeconds));
        }
    }

    private static bool IsStoreFault(Exception exception, CancellationToken cancellationToken)
        => exception is not GdalArtifactPublisher.ArtifactByteLimitException
            && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    // Belongs to the open request: it adds that request's bytes and transfer time, not a request.
    private sealed class MeasuredReadStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            var read = 0;
            var failures = 0;
            try
            {
                read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                return read;
            }
            catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
            {
                failures = 1;
                throw;
            }
            finally
            {
                RasterExecutionRecorder.Current?.ObserveArtifactRead(
                    new ArtifactIoTally(read, Requests: 0, failures, Stopwatch.GetElapsedTime(started).TotalSeconds));
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("Artifact reads are asynchronous.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
