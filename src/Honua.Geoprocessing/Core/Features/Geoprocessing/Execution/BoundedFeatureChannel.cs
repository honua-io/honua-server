// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

// Bounded producer/consumer pipe so fast remote feeds apply backpressure instead of growing worker heap.
internal static class BoundedFeatureChannel
{
    public static async IAsyncEnumerable<IFeature> PipeAsync(
        IAsyncEnumerable<IFeature> source,
        int capacity,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        var channel = Channel.CreateBounded<IFeature>(new BoundedChannelOptions(capacity)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = Task.Run(() => PumpAsync(source, channel.Writer, producerCts.Token), CancellationToken.None);

        try
        {
            await foreach (var feature in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return feature;
            }

            await producer.ConfigureAwait(false);
        }
        finally
        {
            await producerCts.CancelAsync().ConfigureAwait(false);
            await DrainProducerQuietlyAsync(producer).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(
        IAsyncEnumerable<IFeature> source,
        ChannelWriter<IFeature> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await writer.WriteAsync(feature, cancellationToken).ConfigureAwait(false);
            }

            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private static async Task DrainProducerQuietlyAsync(Task producer)
    {
        try
        {
            await producer.ConfigureAwait(false);
        }
        catch
        {
            // Producer errors are already delivered through the channel reader or superseded by consumer abort.
        }
    }
}
