// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Edr;

internal sealed partial class EdrHandler
{
    private const string CoveragesProtocol = "OGC-API-Coverages";
    private const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string CoverageJsonMediaType = "application/prs.coveragejson+json";
    private const string AlternateCoverageJsonMediaType = "application/prs.coverage+json";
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

    public async Task<IResult> GetPositionAsync(HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        if (OgcCommonUtilities.ValidateQueryParameters(context.Request, PositionQueryParameters) is { } parameterError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, parameterError.Value ?? "Invalid query parameters.");
        }

        var resolution = await ResolveAsync(context, collectionId, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var queryError = ValidateOutputFormatAndCrs(context);
        if (queryError is not null)
        {
            return queryError;
        }

        var coords = context.Request.Query["coords"].ToString();
        var parsedPositions = ParsePositions(coords);
        if (!parsedPositions.IsValid)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                parsedPositions.ExceededMaxPositions
                    ? $"Query parameter 'coords' MULTIPOINT may contain at most {MaxPositionPoints} positions."
                    : "Query parameter 'coords' must be a WKT POINT or MULTIPOINT, e.g. coords=POINT(-122.4 37.8) or coords=MULTIPOINT((-122.4 37.8),(-122.3 37.7)).");
        }

        var positions = parsedPositions.Positions;
        var isMultiPoint = parsedPositions.IsMultiPoint;

        // coords are CRS84 lon/lat while RasterInfo.Extent is in the raster's storage CRS, so the
        // gate compares against the CRS84-transformed extent. Every MULTIPOINT member is
        // gated: a partial answer would be indistinguishable from a full one.
        var raster = resolution.Raster;
        var crs84Extent = await ResolveCrs84ExtentAsync(raster, cancellationToken).ConfigureAwait(false);
        if (positions.Any(position => !WithinExtent(crs84Extent, position.Lon, position.Lat)))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Requested position is outside the collection spatial extent.");
        }

        var datetimeError = ValidateDatetime(context, raster, out var temporallyIntersects);
        if (datetimeError is not null)
        {
            return datetimeError;
        }

        var requestedParameterError = ValidateRequestedParameters(context, raster, out var requestedParameters);
        if (requestedParameterError is not null)
        {
            return requestedParameterError;
        }

        if (!temporallyIntersects)
        {
            return Results.NoContent();
        }

        var instant = Iso(ResolveRasterInstant(raster));
        var parameters = BuildParameters(raster, requestedParameters);
        if (!isMultiPoint)
        {
            var (lon, lat) = positions[0];
            var coverage = await SamplePointSeriesAsync(resolution, parameters, lon, lat, cancellationToken).ConfigureAwait(false);

            // The single time instant is carried on the domain via a t-axis serialized as a
            // CoverageJSON time axis (ISO-8601 string values) alongside the numeric x/y axes.
            return CoverageJsonResult(ToCoverageNode(coverage, instant));
        }

        // EDR 1.1 position: a MULTIPOINT answers with a CoverageJSON CoverageCollection holding one
        // PointSeries coverage per requested position, in request order.
        var (positionLease, positionError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(context, "ogc-edr.position", cancellationToken)
            .ConfigureAwait(false);
        if (positionError is not null)
        {
            return positionError;
        }

        using var _positionLeaseScope = positionLease;
        var coverages = new System.Text.Json.Nodes.JsonArray();
        foreach (var (lon, lat) in positions)
        {
            var coverage = await SamplePointSeriesAsync(resolution, parameters, lon, lat, cancellationToken).ConfigureAwait(false);
            coverages.Add(ToCoverageNode(coverage, instant));
        }

        var parametersNode = coverages[0]!["parameters"]!.DeepClone();
        var collection = new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "CoverageCollection",
            ["domainType"] = "PointSeries",
            ["parameters"] = parametersNode,
            ["coverages"] = coverages
        };
        return CoverageJsonResult(collection);
    }

    private async Task<CoverageJson> SamplePointSeriesAsync(
        EdrResolution resolution,
        ImmutableDictionary<string, EdrParameter> parameters,
        double lon,
        double lat,
        CancellationToken cancellationToken)
    {
        var pixel = await _rasterStore
            .IdentifyAsync(resolution.StorageLayerId, resolution.Raster.Id, lon, lat, srid: 4326, rendering: null, cancellationToken)
            .ConfigureAwait(false);

        var ranges = ImmutableDictionary.CreateBuilder<string, CoverageJsonRange>();
        foreach (var parameterName in parameters.Keys)
        {
            var band = BandIndex(parameterName);
            var value = pixel.BandValues.TryGetValue(band, out var raw) ? ToDouble(raw) : null;
            ranges[parameterName] = new CoverageJsonRange
            {
                AxisNames = ImmutableArray.Create("t"),
                Shape = ImmutableArray.Create(1),
                Values = ImmutableArray.Create(value)
            };
        }

        var domain = new CoverageJsonDomain
        {
            DomainType = "PointSeries",
            Axes = ImmutableDictionary<string, CoverageJsonAxis>.Empty
                .Add("x", new CoverageJsonAxis { Values = ImmutableArray.Create(lon) })
                .Add("y", new CoverageJsonAxis { Values = ImmutableArray.Create(lat) }),
            Referencing = BuildReferencing()
        };

        return new CoverageJson
        {
            Domain = domain,
            Parameters = parameters,
            Ranges = ranges.ToImmutable()
        };
    }

    public async Task<IResult> GetCubeAsync(HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        if (OgcCommonUtilities.ValidateQueryParameters(context.Request, CubeQueryParameters) is { } cubeParamError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, cubeParamError.Value ?? "Invalid query parameters.");
        }

        var resolution = await ResolveAsync(context, collectionId, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var queryError = ValidateOutputFormatAndCrs(context);
        if (queryError is not null)
        {
            return queryError;
        }

        if (!TryParseBbox(context.Request.Query["bbox"].ToString(), out var minX, out var minY, out var maxX, out var maxY))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Query parameter 'bbox' must be 'minLon,minLat,maxLon,maxLat'.");
        }

        if (!TryResolveCubeSampleCount(context, out var resolutionCount, out var resolutionError))
        {
            return resolutionError!;
        }
        var raster = resolution.Raster;
        var datetimeError = ValidateDatetime(context, raster, out var temporallyIntersects);
        if (datetimeError is not null)
        {
            return datetimeError;
        }

        var requestedParameterError = ValidateRequestedParameters(context, raster, out var requestedParameters);
        if (requestedParameterError is not null)
        {
            return requestedParameterError;
        }

        if (!temporallyIntersects)
        {
            return Results.NoContent();
        }

        var instant = Iso(ResolveRasterInstant(raster));
        var parameters = BuildParameters(raster, requestedParameters);

        // Sample a bounded regular grid of cell centres inside the bbox using the canonical
        // point-sample pipeline; this returns genuine cube values without decoding raster bytes.
        var (cubeLease, cubeError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(context, "ogc-edr.cube", cancellationToken)
            .ConfigureAwait(false);
        if (cubeError is not null)
        {
            return cubeError;
        }

        using var _cubeLeaseScope = cubeLease;
        var xValues = AxisValues(minX, maxX, resolutionCount);
        var yValues = AxisValues(minY, maxY, resolutionCount);

        var samples = new Dictionary<string, double?[]>(StringComparer.Ordinal);
        foreach (var parameterName in parameters.Keys)
        {
            samples[parameterName] = new double?[xValues.Length * yValues.Length];
        }

        var index = 0;
        for (var yi = 0; yi < yValues.Length; yi++)
        {
            for (var xi = 0; xi < xValues.Length; xi++)
            {
                var pixel = await _rasterStore
                    .IdentifyAsync(resolution.StorageLayerId, raster.Id, xValues[xi], yValues[yi], srid: 4326, rendering: null, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var parameterName in parameters.Keys)
                {
                    var band = BandIndex(parameterName);
                    samples[parameterName][index] = pixel.BandValues.TryGetValue(band, out var raw) ? ToDouble(raw) : null;
                }

                index++;
            }
        }

        var ranges = ImmutableDictionary.CreateBuilder<string, CoverageJsonRange>();
        foreach (var (parameterName, values) in samples)
        {
            ranges[parameterName] = new CoverageJsonRange
            {
                AxisNames = ImmutableArray.Create("y", "x"),
                Shape = ImmutableArray.Create(yValues.Length, xValues.Length),
                Values = values.ToImmutableArray()
            };
        }

        var domain = new CoverageJsonDomain
        {
            DomainType = "Grid",
            Axes = ImmutableDictionary<string, CoverageJsonAxis>.Empty
                .Add("x", new CoverageJsonAxis { Values = xValues.ToImmutableArray() })
                .Add("y", new CoverageJsonAxis { Values = yValues.ToImmutableArray() }),
            Referencing = BuildReferencing()
        };

        var coverage = new CoverageJson
        {
            Domain = domain,
            Parameters = parameters,
            Ranges = ranges.ToImmutable()
        };

        return CoverageJsonResult(ToCoverageNode(coverage, instant));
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

    // ---- metadata building ----

    private async Task<EdrCollection> BuildCollectionAsync(
        MetadataV2Object resource,
        int storageLayerId,
        RasterInfo raster,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var collectionId = storageLayerId.ToString(CultureInfo.InvariantCulture);
        var basePath = $"{baseUrl}/edr/collections/{Uri.EscapeDataString(collectionId)}";
        var outputFormats = OutputFormats;

        // The raster's single instant is its temporal geometry; advertising it lets clients pick a
        // datetime that selects data instead of receiving 204 for a disjoint request.
        var rasterInstant = Iso(ResolveRasterInstant(raster));
        var temporal = new TemporalExtent
        {
            Interval = ImmutableArray.Create(ImmutableArray.Create<string?>(rasterInstant, rasterInstant))
        };

        var extent = new Extent { Temporal = temporal };
        if (raster.Extent is { } e)
        {
            // The storage-CRS extent is advertised in CRS84. If the storage CRS cannot be
            // transformed, the native bbox is labelled with its own EPSG CRS instead of CRS84, as
            // OGC API - Coverages does for the same layer.
            var crs84Extent = await ResolveCrs84ExtentAsync(raster, cancellationToken).ConfigureAwait(false);
            extent = new Extent
            {
                Spatial = crs84Extent is { } bbox
                    ? new SpatialExtent
                    {
                        BoundingBox = ImmutableArray.Create(
                            ImmutableArray.Create(bbox.MinLon, bbox.MinLat, bbox.MaxLon, bbox.MaxLat)),
                        Crs = Crs84
                    }
                    : new SpatialExtent
                    {
                        BoundingBox = ImmutableArray.Create(
                            ImmutableArray.Create(e.XMin, e.YMin, e.XMax, e.YMax)),
                        Crs = string.Create(
                            CultureInfo.InvariantCulture,
                            $"http://www.opengis.net/def/crs/EPSG/0/{ResolveStorageSrid(raster)}")
                    },
                Temporal = temporal
            };
        }

        var links = ImmutableArray.Create(
            Link.Create(basePath, RelationTypes.Self, MediaTypes.Json, resource.Metadata.Title ?? resource.Metadata.Name),
            Link.Create($"{baseUrl}/edr/collections", "parent", MediaTypes.Json, "EDR collections"),
            Link.Create($"{basePath}/position", "data", CoverageJsonMediaType, "Position query"),
            Link.Create($"{basePath}/cube", "data", CoverageJsonMediaType, "Cube query"));

        var variables = new EdrQueryVariables { QueryType = "position", OutputFormats = outputFormats };
        var dataQueries = new EdrDataQueries
        {
            Position = new EdrDataQuery
            {
                Link = new EdrQueryLink { Href = $"{basePath}/position", Variables = variables }
            },
            Cube = new EdrDataQuery
            {
                Link = new EdrQueryLink
                {
                    Href = $"{basePath}/cube",
                    Variables = variables with { QueryType = "cube" }
                }
            }
        };

        return new EdrCollection
        {
            Id = collectionId,
            Title = resource.Metadata.Title ?? resource.Metadata.Name,
            Description = resource.Metadata.Description,
            Links = links,
            Extent = extent,
            DataQueries = dataQueries,
            Crs = SupportedCrs,
            OutputFormats = outputFormats,
            ParameterNames = BuildParameters(raster, requested: null)
        };
    }

    private static ImmutableDictionary<string, EdrParameter> BuildParameters(RasterInfo raster, IReadOnlyCollection<string>? requested)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, EdrParameter>();
        var available = AvailableParameterNames(raster);
        for (var index = 0; index < available.Length; index++)
        {
            var name = available[index];
            if (requested is { Count: > 0 } && !requested.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            builder[name] = new EdrParameter
            {
                Description = LocalizedText($"Coverage band {(index + 1).ToString(CultureInfo.InvariantCulture)}"),
                ObservedProperty = new EdrObservedProperty { Label = LocalizedText(name) }
            };
        }

        // No empty-result fallback: query paths validate 'parameter-name' against
        // AvailableParameterNames first (see ValidateRequestedParameters), so a
        // surviving request always selects at least one offered parameter. Substituting
        // band_1 for an unmatched selection would return a different physical quantity
        // than the client asked for.
        return builder.ToImmutable();
    }

    private static ImmutableDictionary<string, string> LocalizedText(string value) =>
        ImmutableDictionary.CreateRange([KeyValuePair.Create("en", value)]);

    private static ImmutableArray<string> AvailableParameterNames(RasterInfo raster)
    {
        var bandCount = Math.Max(1, raster.BandCount);
        var names = ImmutableArray.CreateBuilder<string>(bandCount);
        for (var band = 1; band <= bandCount; band++)
        {
            names.Add($"band_{band.ToString(CultureInfo.InvariantCulture)}");
        }

        return names.MoveToImmutable();
    }

    private static IResult? ValidateRequestedParameters(HttpContext context, RasterInfo raster, out string[] requested)
    {
        requested = ParseParameterNames(context.Request.Query["parameter-name"].ToString());
        if (requested.Length == 0)
        {
            return null;
        }

        var available = AvailableParameterNames(raster);
        var unknown = requested
            .Where(name => !available.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unknown.Length == 0)
        {
            return null;
        }

        return StandardErrorHelpers.CreateBadRequest(
            context,
            $"Query parameter 'parameter-name' requests parameters this collection does not offer: {string.Join(", ", unknown)}.",
            [$"Available parameter names: {string.Join(", ", available)}."]);
    }

    private static IResult? ValidateMetadataRequest(HttpContext context)
    {
        if (OgcCommonUtilities.ValidateQueryParameters(context.Request, MetadataQueryParameters) is { } parameterError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, parameterError.Value ?? "Invalid query parameters.");
        }

        var format = context.Request.Query["f"].ToString();
        if (!string.IsNullOrWhiteSpace(format) && !IsJsonFormat(format.Trim()))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Query parameter 'f' requests an unsupported metadata format: {format}.");
        }

        if (!IsAcceptable(context, MetadataSupportedMediaTypes))
        {
            return StandardErrorHelpers.CreateNotAcceptable(context, "Requested format is not acceptable.");
        }

        return null;
    }

    private static IResult? ValidateOutputFormatAndCrs(HttpContext context)
    {
        var format = context.Request.Query["f"].ToString();
        if (!string.IsNullOrWhiteSpace(format) && !IsCoverageJsonFormat(format.Trim()))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Query parameter 'f' requests an output format this collection does not offer: {format}.",
                [$"Available output formats: {string.Join(", ", OutputFormats)}."]);
        }

        if (!IsAcceptable(context, CoverageSupportedMediaTypes))
        {
            return StandardErrorHelpers.CreateNotAcceptable(context, "Requested format is not acceptable.");
        }

        var crs = context.Request.Query["crs"].ToString();
        if (!string.IsNullOrWhiteSpace(crs) && !IsCrs84(crs.Trim()))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Query parameter 'crs' requests a coordinate reference system this collection does not offer: {crs}.",
                [$"Available crs: {string.Join(", ", SupportedCrs)}."]);
        }

        return null;
    }

    private static bool IsAcceptable(HttpContext context, IReadOnlyList<string> supportedMediaTypes)
    {
        var accept = context.Request.Headers.Accept;
        if (Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(accept))
        {
            return true;
        }

        var ranges = ContentNegotiationHelpers.ParseAcceptHeader(accept);
        if (ranges.IsDefaultOrEmpty)
        {
            return false;
        }

        return ContentNegotiationHelpers.GetBestQuality(supportedMediaTypes, accept) > 0;
    }

    private static bool IsJsonFormat(string format) =>
        string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, MediaTypes.Json, StringComparison.OrdinalIgnoreCase);

    private static bool IsCoverageJsonFormat(string format) =>
        string.Equals(format, CoverageJsonFormat, StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "covjson", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, CoverageJsonMediaType, StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, AlternateCoverageJsonMediaType, StringComparison.OrdinalIgnoreCase);

    private static bool IsCrs84(string crs) =>
        string.Equals(crs, Crs84Code, StringComparison.OrdinalIgnoreCase)
        || string.Equals(crs, "OGC:CRS84", StringComparison.OrdinalIgnoreCase)
        || string.Equals(crs, "[OGC:CRS84]", StringComparison.OrdinalIgnoreCase)
        || string.Equals(crs, Crs84, StringComparison.OrdinalIgnoreCase)
        || string.Equals(crs, "https://www.opengis.net/def/crs/OGC/1.3/CRS84", StringComparison.OrdinalIgnoreCase);

    private static ImmutableArray<CoverageJsonReferencing> BuildReferencing() =>
        ImmutableArray.Create(
            new CoverageJsonReferencing
            {
                Coordinates = ImmutableArray.Create("x", "y"),
                System = new CoverageJsonReferenceSystem
                {
                    Type = "GeographicCRS",
                    Id = "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
                }
            },
            new CoverageJsonReferencing
            {
                Coordinates = ImmutableArray.Create("t"),
                System = new CoverageJsonReferenceSystem
                {
                    Type = "TemporalRS",
                    Id = "http://www.opengis.net/def/uom/ISO-8601/0/Gregorian",
                    Calendar = "Gregorian"
                }
            });

    // ---- parsing helpers ----

    private readonly record struct PositionParseResult
    {
        public bool IsValid { get; init; }
        public (double Lon, double Lat)[] Positions { get; init; }
        public bool IsMultiPoint { get; init; }
        public bool ExceededMaxPositions { get; init; }
    }

    private static PositionParseResult ParsePositions(string coords)
    {
        if (string.IsNullOrWhiteSpace(coords))
        {
            return new PositionParseResult { Positions = [] };
        }

        var trimmed = coords.Trim();
        if (!trimmed.StartsWith("MULTIPOINT", StringComparison.OrdinalIgnoreCase))
        {
            return TryParsePoint(trimmed, out var lon, out var lat)
                ? new PositionParseResult { IsValid = true, Positions = [(lon, lat)] }
                : new PositionParseResult { Positions = [] };
        }

        var open = trimmed.IndexOf('(');
        if (open < "MULTIPOINT".Length || trimmed[^1] != ')')
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true };
        }

        var qualifier = trimmed["MULTIPOINT".Length..open].Trim();
        if (qualifier.Length > 0 && !string.Equals(qualifier, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true };
        }

        return ParseMultiPointBody(trimmed[open..]);
    }

    private static PositionParseResult ParseMultiPointBody(string body)
    {
        if (body.Length < 2 || body[0] != '(' || body[^1] != ')')
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true };
        }

        var rawMembers = body[1..^1].Split(',', StringSplitOptions.TrimEntries);
        if (rawMembers.Length > MaxPositionPoints)
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true, ExceededMaxPositions = true };
        }

        var parsed = new List<(double Lon, double Lat)>(rawMembers.Length);
        foreach (var rawMember in rawMembers)
        {
            if (ParseMultiPointMember(rawMember) is not { } position)
            {
                return new PositionParseResult { Positions = [], IsMultiPoint = true };
            }

            parsed.Add(position);
        }

        var positions = parsed.ToArray();
        return new PositionParseResult { IsValid = positions.Length > 0, Positions = positions, IsMultiPoint = true };
    }

    private static (double Lon, double Lat)? ParseMultiPointMember(string rawMember)
    {
        if (string.IsNullOrWhiteSpace(rawMember))
        {
            return null;
        }

        string inner;
        if (rawMember.StartsWith('(') || rawMember.EndsWith(')'))
        {
            if (!rawMember.StartsWith('(') || !rawMember.EndsWith(')') || rawMember.Length < 2)
            {
                return null;
            }

            inner = rawMember[1..^1].Trim();
        }
        else
        {
            inner = rawMember;
        }

        if (inner.Contains('(') || inner.Contains(')') || inner.Contains(',')
            || !TryParseOrdinates(inner.Split(' ', StringSplitOptions.RemoveEmptyEntries), out var lon, out var lat))
        {
            return null;
        }

        return (lon, lat);
    }

    private static bool TryParsePoint(string coords, out double lon, out double lat)
    {
        lon = 0;
        lat = 0;
        if (string.IsNullOrWhiteSpace(coords))
        {
            return false;
        }

        var trimmed = coords.Trim();
        var open = trimmed.IndexOf('(');
        var close = trimmed.IndexOf(')');
        if (!trimmed.StartsWith("POINT", StringComparison.OrdinalIgnoreCase)
            || open < "POINT".Length
            || close <= open
            || close != trimmed.Length - 1)
        {
            return false;
        }

        var qualifier = trimmed["POINT".Length..open].Trim();
        if (qualifier.Length > 0 && !string.Equals(qualifier, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var inner = trimmed[(open + 1)..close];
        if (inner.Contains('(') || inner.Contains(')') || inner.Contains(','))
        {
            return false;
        }

        return TryParseOrdinates(
            inner.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            out lon,
            out lat);
    }

    private static bool TryParseOrdinates(string[] ordinates, out double lon, out double lat)
    {
        lon = 0;
        lat = 0;
        return ordinates.Length is 2 or 3
            && double.TryParse(ordinates[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lon)
            && double.IsFinite(lon)
            && double.TryParse(ordinates[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
            && double.IsFinite(lat)
            && (ordinates.Length == 2
                || (double.TryParse(ordinates[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)
                    && double.IsFinite(z)));
    }

    private static bool TryParseBbox(string bbox, out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = minY = maxX = maxY = 0;
        var parsed = BoundingBoxOrdinates.Parse(bbox);
        if (!parsed.Succeeded || !parsed.Ordinates.All(double.IsFinite))
        {
            return false;
        }

        if (parsed.Ordinates.Length == 6 && parsed.Ordinates[2] > parsed.Ordinates[5])
        {
            return false;
        }

        (minX, minY, maxX, maxY) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        return maxX > minX
            && maxY > minY
            && minX >= -180.0
            && maxX <= 180.0
            && minY >= -90.0
            && maxY <= 90.0;
    }

    private static string[] ParseParameterNames(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IResult? ValidateDatetime(HttpContext context, RasterInfo raster, out bool intersects)
    {
        intersects = true;
        var datetime = context.Request.Query["datetime"].ToString();
        if (string.IsNullOrWhiteSpace(datetime))
        {
            return null;
        }

        if (!IsRfc3339InstantOrInterval(datetime) ||
            !OgcTemporalFilterParser.TryParseRange(datetime, out var start, out var end, out _))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Query parameter 'datetime' must be an RFC 3339 instant or an interval 'start/end' where either end may be '..', e.g. datetime=2024-05-01T00:00:00Z/..");
        }

        var instant = ResolveRasterInstant(raster);
        intersects = (start is not { } from || instant >= from)
            && (end is not { } to || instant <= to);
        return null;
    }

    private static bool IsRfc3339InstantOrInterval(string datetime)
    {
        var parts = datetime.Split('/');
        return parts.Length switch
        {
            1 => Rfc3339DateTime().IsMatch(parts[0]),
            2 => parts.All(static part => part is "" or ".." || Rfc3339DateTime().IsMatch(part)),
            _ => false
        };
    }

    // RFC 3339 date-time: full-date "T" partial-time with optional fractional seconds and a
    // mandatory "Z" or numeric UTC offset.
    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?([Zz]|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Rfc3339DateTime();

    private static DateTimeOffset ResolveRasterInstant(RasterInfo raster)
        => raster.AcquisitionDate ?? raster.CreatedAt;

    private static bool TryResolveCubeSampleCount(HttpContext context, out int sampleCount, out IResult? error)
    {
        if (!context.Request.Query.TryGetValue("resolution-x", out var resolutionValues))
        {
            sampleCount = DefaultCubeAxisSamples;
            error = null;
            return true;
        }

        var raw = resolutionValues.ToString().Trim();
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
        {
            sampleCount = 0;
            error = StandardErrorHelpers.CreateBadRequest(
                context,
                "Query parameter 'resolution-x' must be a positive integer.");
            return false;
        }

        sampleCount = Math.Min(count, MaxCubeAxisSamples);
        error = null;
        return true;
    }

    private static double[] AxisValues(double min, double max, int count)
    {
        if (count <= 1)
        {
            return [(min * 0.5) + (max * 0.5)];
        }

        var step = (max / count) - (min / count);
        var values = new double[count];
        for (var i = 0; i < count; i++)
        {
            // Cell-centre sampling.
            values[i] = min + (step * (i + 0.5));
        }

        return values;
    }

    // RasterInfo.Extent is populated in the raster's storage SRID, not CRS84.
    private async Task<(double MinLon, double MinLat, double MaxLon, double MaxLat)?> ResolveCrs84ExtentAsync(
        RasterInfo raster,
        CancellationToken cancellationToken)
    {
        if (raster.Extent is not { } e)
        {
            return null;
        }

        return await OgcExtentTransformer
            .TryTransformExtentToCrs84Async(
                e.XMin,
                e.YMin,
                e.XMax,
                e.YMax,
                ResolveStorageSrid(raster),
                _coordinateTransformService,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static int ResolveStorageSrid(RasterInfo raster)
        => raster.Extent?.Srid ?? raster.Srid ?? 4326;

    private static bool WithinExtent(
        (double MinLon, double MinLat, double MaxLon, double MaxLat)? extent,
        double lon,
        double lat)
    {
        if (extent is not { } e)
        {
            return true; // No declared or transformable extent: accept and let the store decide.
        }

        return lon >= e.MinLon && lon <= e.MaxLon && lat >= e.MinLat && lat <= e.MaxLat;
    }

    private static int BandIndex(string parameterName)
    {
        var underscore = parameterName.LastIndexOf('_');
        return underscore >= 0
            && int.TryParse(parameterName[(underscore + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var band)
            && band > 0
                ? band
                : 1;
    }

    private static double? ToDouble(object? value) => value switch
    {
        null => null,
        double d => double.IsFinite(d) ? d : null,
        float f => float.IsFinite(f) ? f : null,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        decimal m => (double)m,
        IConvertible convertible => convertible.ToDouble(CultureInfo.InvariantCulture) is var converted && double.IsFinite(converted)
            ? converted
            : null,
        _ => null
    };

    // UTC RFC 3339 instant. Fractional seconds are kept (and omitted with their period when zero)
    // so an advertised time round-trips exactly through the datetime parameter.
    private static string Iso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    // CoverageJSON puts the t-axis values (ISO strings) on the domain alongside numeric
    // x/y axes; the source-gen NdArray axis dictionary is numeric-only, so the time axis is
    // merged into the serialized document via a post-step that adds the "t" string axis.
    private static System.Text.Json.Nodes.JsonNode ToCoverageNode(CoverageJson coverage, string instant)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(coverage, EdrJsonContext.Default.CoverageJson)!;
        var axes = node["domain"]!["axes"]!.AsObject();
        var timeAxis = System.Text.Json.JsonSerializer.SerializeToNode(
            new CoverageJsonTimeAxis { Values = ImmutableArray.Create(instant) },
            EdrJsonContext.Default.CoverageJsonTimeAxis)!;
        axes["t"] = timeAxis;
        return node;
    }

    private static IResult CoverageJsonResult(System.Text.Json.Nodes.JsonNode document)
        => Results.Text(document.ToJsonString(), CoverageJsonMediaType);
}
