// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed record BoundedMaterializationRequest
{
    public required string ProcessId { get; init; }
    public required string InputLabel { get; init; }
    public string? InputReference { get; init; }
    public required GeoprocessingExecutorOptions Options { get; init; }
}

internal static class BoundedMaterializationGuard
{
    private const long BaseFeatureOverheadBytes = 64L;
    private const long BytesPerCoordinate = 24L;

    public static void EnsureReceiptWithinBounds(BoundedMaterializationRequest request)
    {
        if (!DurableFeatureStream.TryParse(request.InputReference, out var descriptor) || descriptor is null)
        {
            return;
        }

        var (maxFeatures, maxBytes, reason) = ProcessStreamingCatalog.ResolveEffectiveBounds(
            request.ProcessId, request.Options);
        if (descriptor.Count > maxFeatures)
        {
            throw ExceededFeatures(request, new BoundBreach(descriptor.Count, maxFeatures, reason));
        }

        if (descriptor.Bytes > maxBytes)
        {
            throw ExceededBytes(request, new BoundBreach(descriptor.Bytes, maxBytes, reason));
        }
    }

    public static async Task<FeatureCollection> DrainAsync(
        IAsyncEnumerable<IFeature> stream,
        BoundedMaterializationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        EnsureReceiptWithinBounds(request);

        var (maxFeatures, maxBytes, reason) = ProcessStreamingCatalog.ResolveEffectiveBounds(
            request.ProcessId, request.Options);

        var collection = new FeatureCollection();
        long estimatedBytes = 0;

        await foreach (var feature in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var nextCount = collection.Count + 1L;
            if (nextCount > maxFeatures)
            {
                throw ExceededFeatures(request, new BoundBreach(nextCount, maxFeatures, reason));
            }

            estimatedBytes += EstimateFeatureBytes(feature);
            if (estimatedBytes > maxBytes)
            {
                throw ExceededBytes(request, new BoundBreach(estimatedBytes, maxBytes, reason));
            }

            collection.Add(feature);
        }

        return collection;
    }

    internal static long EstimateFeatureBytes(IFeature feature)
    {
        var estimate = BaseFeatureOverheadBytes;
        if (feature.Geometry is { } geometry)
        {
            estimate += (long)geometry.NumPoints * BytesPerCoordinate;
        }

        if (feature.Attributes is { } attributes)
        {
            foreach (var name in attributes.GetNames())
            {
                estimate += Encoding.UTF8.GetByteCount(name) + 12L;
                estimate += EstimateValueBytes(attributes.GetOptionalValue(name));
            }
        }

        return estimate;
    }

    private static long EstimateValueBytes(object? value) => value switch
    {
        null => 4L,
        string text => Encoding.UTF8.GetByteCount(text) + 2L,
        byte[] bytes => (bytes.LongLength * 4L / 3L) + 4L,
        bool => 5L,
        _ => Encoding.UTF8.GetByteCount(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty) + 2L,
    };

    private readonly record struct BoundBreach(long Actual, long Limit, string Reason);

    private static TransformInputException ExceededFeatures(
        BoundedMaterializationRequest request,
        BoundBreach breach)
        => new(string.Create(
            CultureInfo.InvariantCulture,
            $"'{request.InputLabel}' exceeds the BoundedMaterialization feature cap for {request.ProcessId} ({breach.Actual} > {breach.Limit} features). {breach.Reason} Narrow or filter the input before this step, or raise Geoprocessing:Executors:MaxBoundedMaterializationFeatures."));

    private static TransformInputException ExceededBytes(
        BoundedMaterializationRequest request,
        BoundBreach breach)
        => new(string.Create(
            CultureInfo.InvariantCulture,
            $"'{request.InputLabel}' exceeds the BoundedMaterialization memory cap for {request.ProcessId} ({breach.Actual} > {breach.Limit} bytes). {breach.Reason} Narrow or filter the input before this step, or raise Geoprocessing:Executors:MaxBoundedMaterializationBytes."));
}
