// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.IO;

namespace Honua.Worker.Gdal.Execution;

// Reports the bytes, time and faults of artifact-store operations to the running dispatch.
internal static class ArtifactStoreMeter
{
    public static async Task<RasterContentIdentity> MeasureWriteAsync(
        Func<Task<RasterContentIdentity>> write, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var tally = new ArtifactIoTally { Requests = 1 };
        try
        {
            var identity = await write().ConfigureAwait(false);
            tally = tally with { Bytes = identity.SizeBytes };
            return identity;
        }
        catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
        {
            tally = tally with { Failures = 1 };
            throw;
        }
        finally
        {
            RasterExecutionRecorder.Current?.ObserveArtifactWrite(tally with { Seconds = SecondsSince(started) });
        }
    }

    public static async Task<bool> MeasureLeaseAsync(Func<Task<bool>> acquire, CancellationToken cancellationToken)
    {
        var acquired = await MeasureReadAsync(new ArtifactIoTally { Requests = 1 }, acquire, cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            ObserveUnavailable();
        }

        return acquired;
    }

    public static async Task<Stream?> MeasureOpenAsync(Func<Task<Stream?>> open, CancellationToken cancellationToken)
    {
        var stream = await MeasureReadAsync(new ArtifactIoTally { Requests = 1 }, open, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            ObserveUnavailable();
            return null;
        }

        RasterExecutionRecorder.Current?.ObserveCacheBypass();
        return new MeasuredReadStream(stream);
    }

    // The store answered, but not with the object the job needs.
    private static void ObserveUnavailable()
        => RasterExecutionRecorder.Current?.ObserveArtifactRead(new ArtifactIoTally { Failures = 1 });

    private static async Task<T> MeasureReadAsync<T>(
        ArtifactIoTally tally, Func<Task<T>> read, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
        {
            tally = tally with { Failures = 1 };
            throw;
        }
        finally
        {
            RasterExecutionRecorder.Current?.ObserveArtifactRead(tally with { Seconds = SecondsSince(started) });
        }
    }

    // The publisher's own byte limit surfaces through the content stream while the store reads it.
    private static bool IsStoreFault(Exception exception, CancellationToken cancellationToken)
        => exception is not GdalArtifactPublisher.ArtifactByteLimitException
            && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private static double SecondsSince(long started) => Stopwatch.GetElapsedTime(started).TotalSeconds;

    // Belongs to the open request: it adds that request's bytes and transfer time, not a request.
    private sealed class MeasuredReadStream(Stream inner) : DelegatingStream(inner)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await MeasureReadAsync(
                default, () => Inner.ReadAsync(buffer, cancellationToken).AsTask(), cancellationToken).ConfigureAwait(false);
            RasterExecutionRecorder.Current?.ObserveArtifactRead(new ArtifactIoTally { Bytes = read });
            return read;
        }
    }
}
