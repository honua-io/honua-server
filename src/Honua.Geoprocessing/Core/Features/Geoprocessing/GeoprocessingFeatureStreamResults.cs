// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Geoprocessing.Execution;

namespace Honua.Geoprocessing;

internal sealed record FeatureStreamRouteContext(
    string JobId,
    IGeoprocessingOutputObjectStore? Store,
    string? BaseUrl = null);

internal sealed record FeatureStreamMaterializeRequest
{
    public required ExecutionJobRecord Job { get; init; }

    public required IGeoprocessingFeatureStreamReader? Reader { get; init; }

    public required long MaximumBytes { get; init; }
}

internal sealed record FeatureStreamInlineProjection(
    FeatureStreamRouteContext Route,
    FeatureStreamMaterializeRequest Materialize);

// A feature result too large to inline is held as an internal stream receipt that names storage
// objects. Workflows and imports read the receipt; clients get the features or the authenticated
// content route instead, never the receipt.
internal static class GeoprocessingFeatureStreamResults
{
    public const string MediaType = "application/geo+json";

    public static bool IsFeatureStream(ArtifactRef artifact) => FeatureStreamArtifact.IsStreamReference(artifact.Uri);

    public static bool CanServe(string? reference, IGeoprocessingOutputObjectStore? store)
        => DurableFeatureStream.TryParse(reference, out var descriptor)
           && RasterOutputContentRoutes.CanServe(store, descriptor!.Provider.ToString(), descriptor.StoreReference);

    public static string? ResolveContentRoute(ArtifactRef artifact, int artifactIndex, FeatureStreamRouteContext route)
    {
        if (!CanServe(artifact.Uri, route.Store))
        {
            return null;
        }

        return route.BaseUrl is null
            ? RasterOutputContentRoutes.BuildRelative(route.JobId, artifactIndex)
            : RasterOutputContentRoutes.Build(route.BaseUrl, route.JobId, artifactIndex);
    }

    public static AnalysisResultPackage WithContentRoutes(AnalysisResultPackage package, FeatureStreamRouteContext route)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArtifactRef[]? projected = null;
        for (var index = 0; index < package.Artifacts.Count; index++)
        {
            var artifact = package.Artifacts[index];
            if (!IsFeatureStream(artifact))
            {
                continue;
            }

            projected ??= package.Artifacts.ToArray();
            projected[index] = artifact with
            {
                Uri = ResolveContentRoute(artifact, index, route),
                ContentType = MediaType,
            };
        }

        return projected is null ? package : package with { Artifacts = projected };
    }

    // Each feature stream becomes inline GeoJSON when it fits the limit, else its content route.
    public static async Task<AnalysisResultPackage> WithFeaturesOrContentRoutesAsync(
        AnalysisResultPackage package,
        FeatureStreamInlineProjection projection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArtifactRef[]? projected = null;
        for (var index = 0; index < package.Artifacts.Count; index++)
        {
            var artifact = package.Artifacts[index];
            if (!IsFeatureStream(artifact))
            {
                continue;
            }

            var inline = await TryMaterializeDataUriAsync(artifact.Uri!, projection.Materialize, cancellationToken)
                .ConfigureAwait(false);
            projected ??= package.Artifacts.ToArray();
            projected[index] = artifact with
            {
                Uri = inline ?? ResolveContentRoute(artifact, index, projection.Route),
                ContentType = MediaType,
            };
        }

        return projected is null ? package : package with { Artifacts = projected };
    }

    // Returns a GeoJSON FeatureCollection data URI, or null when the stream is larger than the limit or unavailable.
    public static async Task<string?> TryMaterializeDataUriAsync(
        string reference,
        FeatureStreamMaterializeRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Reader is null
            || request.MaximumBytes <= 0
            || !DurableFeatureStream.TryParse(reference, out var descriptor)
            || descriptor!.Bytes > request.MaximumBytes)
        {
            return null;
        }

        using var body = new MemoryStream();
        try
        {
            await GeoprocessingImportArtifactWriter.WriteAsync(
                reference,
                request.Job,
                body,
                request.Reader,
                request.MaximumBytes,
                request.MaximumBytes,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException)
        {
            return null;
        }

        return FeatureCollectionArtifact.BuildDataUri(body.ToArray());
    }
}
