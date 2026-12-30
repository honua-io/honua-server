// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Edr;

internal sealed partial class EdrHandler
{
    private const string CoveragesProtocol = "OGC-API-Coverages";
    private const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string CoverageJsonMediaType = "application/prs.coverage+json";
    private const string AlternateCoverageJsonMediaType = "application/prs.coveragejson+json";
    private const string CoverageJsonFormat = "CoverageJSON";
    private const string Crs84Code = "CRS84";

    private static readonly ImmutableHashSet<string> MetadataQueryParameters =
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "f", "token");

    private static readonly ImmutableHashSet<string> PositionQueryParameters =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "coords",
            "datetime",
            "parameter-name",
            "crs",
            "f",
            "token");

    private static readonly ImmutableHashSet<string> CubeQueryParameters =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "bbox",
            "datetime",
            "parameter-name",
            "resolution-x",
            "crs",
            "f",
            "token");

    private static readonly string[] MetadataSupportedMediaTypes =
    [
        MediaTypes.Json
    ];

    private static readonly string[] CoverageSupportedMediaTypes =
    [
        CoverageJsonMediaType,
        AlternateCoverageJsonMediaType,
        MediaTypes.Json
    ];

    // Every output format and CRS a collection advertises (output_formats / crs). The position
    // and cube queries bind `f` and `crs` to these lists, so an unadvertised value is a 400
    // rather than a silently CoverageJSON/CRS84 answer.
    private static readonly ImmutableArray<string> OutputFormats = ImmutableArray.Create(CoverageJsonFormat);
    private static readonly ImmutableArray<string> SupportedCrs = ImmutableArray.Create(Crs84Code);

    // Bound position and cube sampling so a single request cannot fan out into excessive point-sample queries.
    internal const int MaxPositionPoints = 100;
    internal const int MaxCubeAxisSamples = 20;
    private const int DefaultCubeAxisSamples = 8;

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly ICoordinateTransformService _coordinateTransformService;

    public EdrHandler(EdrDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _graphProvider = dependencies.GraphProvider;
        _rasterStore = dependencies.RasterStore;
        _coordinateTransformService = dependencies.CoordinateTransformService;
    }

    public static IResult GetLandingPage(HttpContext context)
    {
        if (ValidateMetadataRequest(context) is { } validationError)
        {
            return validationError;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var basePath = $"{baseUrl}/edr";
        var links = ImmutableArray.Create(
            Link.Create(basePath, RelationTypes.Self, MediaTypes.Json, "EDR landing page"),
            Link.Create($"{basePath}/openapi.json", RelationTypes.ServiceDesc, MediaTypes.OpenApi, "API definition"),
            Link.Create($"{basePath}/conformance", RelationTypes.Conformance, MediaTypes.Json, "Conformance"),
            Link.Create($"{basePath}/collections", RelationTypes.Data, MediaTypes.Json, "EDR collections"));
        return Results.Json(new EdrLandingPage { Links = links }, EdrJsonContext.Default.EdrLandingPage);
    }

    public static Task<IResult> GetOpenApiSpecAsync(HttpContext context, IWebHostEnvironment environment)
    {
        const string fallbackSpec = """
        {
          "openapi": "3.0.3",
          "info": {
            "title": "Honua OGC API Environmental Data Retrieval",
            "version": "1.0.0"
          },
          "paths": {}
        }
        """;

        return OgcCoreMetadataUtilities.GetOpenApiSpecAsync(
            context,
            context.Request.Query["f"],
            environment,
            MetadataQueryParameters,
            "ogc-edr-openapi.json",
            fallbackSpec);
    }

    public static IResult GetConformance(HttpContext context)
    {
        if (ValidateMetadataRequest(context) is { } validationError)
        {
            return validationError;
        }

        var conformsTo = ImmutableArray.Create(
            "http://www.opengis.net/spec/ogcapi-edr-1/1.0/conf/core",
            "http://www.opengis.net/spec/ogcapi-edr-1/1.1/conf/core",
            "http://www.opengis.net/spec/ogcapi-edr-1/1.1/conf/position",
            "http://www.opengis.net/spec/ogcapi-edr-1/1.1/conf/cube",
            "http://www.opengis.net/spec/ogcapi-edr-1/1.1/conf/json",
            "http://www.opengis.net/spec/ogcapi-edr-1/1.1/conf/covjson");
        return Results.Json(new EdrConformance { ConformsTo = conformsTo }, EdrJsonContext.Default.EdrConformance);
    }

    public async Task<IResult> GetCollectionsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (ValidateMetadataRequest(context) is { } validationError)
        {
            return validationError;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var byCollection = await LayerValidationHelpers.ResolveStorageCollectionsWithAccessV2Async(
            context, snapshot, new(CoveragesProtocol) { CancellationToken = cancellationToken }).ConfigureAwait(false);

        var collections = ImmutableArray.CreateBuilder<EdrCollection>();
        foreach (var entry in byCollection.Where(static pair => pair.Value.IsValid).OrderBy(static pair => pair.Key))
        {
            var storageLayerId = entry.Key;
            var raster = await GetRasterAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
            if (raster is null)
            {
                continue;
            }

            collections.Add(await BuildCollectionAsync(
                    entry.Value.Resource!, storageLayerId, raster.Value, baseUrl, cancellationToken)
                .ConfigureAwait(false));
        }

        var links = ImmutableArray.Create(
            Link.Create($"{baseUrl}/edr/collections", RelationTypes.Self, MediaTypes.Json, "EDR collections"),
            Link.Create($"{baseUrl}/edr", "parent", MediaTypes.Json, "Landing page"));

        return Results.Json(
            new EdrCollections { Collections = collections.ToImmutable(), Links = links },
            EdrJsonContext.Default.EdrCollections);
    }

    public async Task<IResult> GetCollectionAsync(HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        if (ValidateMetadataRequest(context) is { } validationError)
        {
            return validationError;
        }

        var resolution = await ResolveAsync(context, collectionId, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var collection = await BuildCollectionAsync(resolution.Resource!, resolution.StorageLayerId, resolution.Raster, baseUrl, cancellationToken)
            .ConfigureAwait(false);
        return Results.Json(collection, EdrJsonContext.Default.EdrCollection);
    }

    // ---- resolution ----

    private readonly record struct EdrResolution(
        MetadataV2Object? Resource,
        int StorageLayerId,
        RasterInfo Raster,
        IResult? Error);

    private async Task<EdrResolution> ResolveAsync(HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        var validation = await LayerValidationHelpers.ValidateStorageCollectionWithAccessV2Async(
            context, collectionId, requiredProtocol: CoveragesProtocol, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return new EdrResolution(null, 0, default, validation.ErrorResult);
        }

        var snapshot = validation.Snapshot
            ?? await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(validation.Publication!);
        if (!storageLayerId.HasValue)
        {
            return new EdrResolution(null, 0, default,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' does not expose a coverage."));
        }

        var raster = await GetRasterAsync(storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        if (raster is null)
        {
            return new EdrResolution(null, 0, default,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' does not expose a coverage."));
        }

        return new EdrResolution(validation.Resource!, storageLayerId.Value, raster.Value, null);
    }

    private async Task<RasterInfo?> GetRasterAsync(int layerId, CancellationToken cancellationToken)
    {
        var raster = await _rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (raster is null)
        {
            return null;
        }

        if (raster.Value.Extent is null)
        {
            var extent = await _rasterStore.GetExtentAsync(layerId, raster.Value.Id, cancellationToken).ConfigureAwait(false);
            if (extent.HasValue)
            {
                raster = raster.Value with { Extent = extent };
            }
        }

        return raster;
    }
}
