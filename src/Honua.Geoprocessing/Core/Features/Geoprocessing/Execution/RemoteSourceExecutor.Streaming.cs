// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class RemoteSourceExecutor
{
    private sealed record RemoteStreamCall(IDagFeatureSource Source, DagSourceRequest Request, string OperationId);

    private sealed record RemoteReadRequest(IDagFeatureSource Source, DagSourceRequest Request, long InlineByteCap);

    private async Task<FeatureStreamPublisher.PublishResult> StreamAndPublishAsync(
        RemoteStreamCall call,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var opts = _options.CurrentValue;
        var managed = context as ManagedFeatureStreamContext;
        var stagingEnabled = IsStagingEnabled(managed);
        var limits = managed?.StreamingLimits ?? GeoprocessingStreamingLimits.From(opts);
        var inlineCap = stagingEnabled ? long.MaxValue : opts.MaxArtifactBytes;

        var rawFeatures = ReadNtsFeaturesAsync(
            new RemoteReadRequest(call.Source, call.Request, inlineCap), cancellationToken);
        var backpressured = BoundedFeatureChannel.PipeAsync(rawFeatures, limits.MaxStreamBufferFeatures, cancellationToken);
        var publishRequest = new FeatureStreamPublishRequest
        {
            Features = backpressured,
            ProcessId = _processId,
            InputCount = -1,
            OutputRootDirectory = opts.OutputRootDirectory,
            OperationId = call.OperationId,
            InlineThresholdBytes = ResolveInlineThreshold(managed, opts),
            ExecutionContext = context,
            ExtraInlineMembers = BuildInlineExtraMembers(call.Request),
            Limits = limits,
        };

        var published = await FeatureStreamPublisher.PublishAsync(publishRequest, cancellationToken)
            .ConfigureAwait(false);

        if (!stagingEnabled)
        {
            EnsureInlineArtifactWithinLimit(published.ArtifactReference, opts);
        }

        return published;
    }

    private void EnsureInlineArtifactWithinLimit(string artifactReference, GeoprocessingExecutorOptions opts)
    {
        if (!artifactReference.StartsWith(FeatureCollectionArtifact.DataUriPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var encodedLength = artifactReference.Length - FeatureCollectionArtifact.DataUriPrefix.Length;
        var approxBytes = (long)encodedLength * 3L / 4L;
        if (approxBytes > opts.MaxArtifactBytes)
        {
            throw new TransformInputException(
                $"{_processId} artifact size exceeds configured MaxArtifactBytes={opts.MaxArtifactBytes}.");
        }
    }

    private async IAsyncEnumerable<IFeature> ReadNtsFeaturesAsync(
        RemoteReadRequest read,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var geoJsonReader = GeoJsonArtifactCodec.CreateReader(DefaultCoordinateSrid());
        long streamingByteEstimate = 0L;

        await foreach (var sourceFeature in read.Source.ReadAsync(read.Request, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (read.InlineByteCap < long.MaxValue)
            {
                streamingByteEstimate += EstimateSourceFeatureBytes(sourceFeature);
                if (streamingByteEstimate > read.InlineByteCap)
                {
                    throw new TransformInputException(
                        $"{_processId} artifact size exceeds configured MaxArtifactBytes={read.InlineByteCap} during streaming.");
                }
            }

            yield return ConvertSourceFeature(sourceFeature, geoJsonReader);
        }
    }

    private static Feature ConvertSourceFeature(DagSourceFeature sourceFeature, GeoJsonArtifactReader geoJsonReader)
    {
        if (sourceFeature.GeometryEwkb is not { Length: > 0 } ewkb)
        {
            return LayerSourcedFeatureExecutor.ToNtsFeature(sourceFeature, geoJsonReader);
        }

        NetTopologySuite.Geometries.Geometry geometry;
        try
        {
            var fallbackSrid = sourceFeature.Srid is > 0 and var srid ? srid : geoJsonReader.Srid;
            geometry = FeatureStreamEwkbCodec.DecodeBytes(ewkb, fallbackSrid);
        }
        catch (InvalidDataException ex)
        {
            throw new TransformInputException("layer feature contains invalid EWKB geometry.", ex);
        }

        var attributes = new AttributesTable();
        foreach (var (key, value) in sourceFeature.Attributes)
        {
            if (!attributes.Exists(key))
            {
                attributes.Add(key, value);
            }
        }

        return new Feature(geometry, attributes);
    }

    private static long EstimateSourceFeatureBytes(DagSourceFeature sourceFeature)
    {
        var geometryBytes = sourceFeature.GeometryEwkb is { Length: > 0 } ewkb
            ? ewkb.LongLength
            : Encoding.UTF8.GetByteCount(sourceFeature.GeometryGeoJson ?? "null");

        long attributeBytes = 0;
        foreach (var kv in sourceFeature.Attributes)
        {
            attributeBytes += Encoding.UTF8.GetByteCount(kv.Key)
                + Encoding.UTF8.GetByteCount(kv.Value?.ToString() ?? "null")
                + 10L;
        }

        return geometryBytes + attributeBytes;
    }

    private IReadOnlyList<(string Name, object Value)>? BuildInlineExtraMembers(DagSourceRequest request)
        => (_processId is "source.honua-layer" or FeatureServiceSourceId) && request.OutputSrid is { } outputSrid
            ? [("srid", outputSrid)]
            : null;

    private static bool IsStagingEnabled(ManagedFeatureStreamContext? managed)
        => managed is { Store: not null, Jobs: not null, Options.Enabled: true };

    private static long ResolveInlineThreshold(
        ManagedFeatureStreamContext? managed,
        GeoprocessingExecutorOptions opts)
        => IsStagingEnabled(managed)
            ? Math.Min(FeatureStreamArtifact.DefaultInlineThresholdBytes, managed!.Options.MaxInlineArtifactBytes)
            : managed is not null
                ? Math.Min(managed.Options.MaxInlineArtifactBytes, opts.MaxArtifactBytes)
                : Math.Min(FeatureStreamArtifact.DefaultInlineThresholdBytes, opts.MaxArtifactBytes);
}
