// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Edr;

internal sealed partial class EdrHandler
{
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
}
