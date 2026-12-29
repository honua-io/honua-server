// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

public static partial class PublicCatalogQueryParser
{
    private static ParseOutcome<IReadOnlyList<string>> ReadTypes(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters)
    {
        var tokens = ReadTokenList(parameters, "type");
        if (!tokens.IsValid || tokens.Value.Count == 0)
        {
            return tokens;
        }

        var normalized = new List<string>(tokens.Value.Count);
        foreach (var raw in tokens.Value)
        {
            var kind = raw.ToLowerInvariant() switch
            {
                "service" or "services" => PublicCatalogItemKinds.Service,
                "layer" or "layers" => PublicCatalogItemKinds.Layer,
                "folder" or "folders" => PublicCatalogItemKinds.Folder,
                _ => null,
            };
            if (kind is null)
            {
                return new([], "'type' must contain only service, layer, or folder.");
            }

            if (!normalized.Contains(kind, StringComparer.Ordinal))
            {
                normalized.Add(kind);
            }
        }

        return new(normalized, null);
    }

    private static ParseOutcome<IReadOnlyList<string>> ReadProtocols(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters)
    {
        var tokens = ReadTokenList(parameters, "protocol");
        if (!tokens.IsValid || tokens.Value.Count == 0)
        {
            return tokens;
        }

        var normalized = new List<string>(tokens.Value.Count);
        foreach (var raw in tokens.Value)
        {
            var canonical = NormalizeProtocolToken(raw);
            if (canonical is null)
            {
                return new([], $"Unknown protocol filter '{raw}'.");
            }

            if (!normalized.Contains(canonical, StringComparer.OrdinalIgnoreCase))
            {
                normalized.Add(canonical);
            }
        }

        return new(normalized, null);
    }

    internal static string? NormalizeProtocolToken(string raw)
    {
        var compact = raw.Trim();
        if (compact.Length == 0)
        {
            return null;
        }

        return compact.ToLowerInvariant() switch
        {
            "featureserver" or "geoservices-featureserver" => ServiceProtocols.FeatureServer,
            "mapserver" or "geoservices-mapserver" => ServiceProtocols.MapServer,
            "imageserver" or "geoservices-imageserver" => ServiceProtocols.ImageServer,
            "gpserver" or "geoservices-gpserver" => ServiceProtocols.GPServer,
            "vectortileserver" or "geoservices-vectortileserver" or "vector-tiles" or "vectortiles" or "mvt" =>
                ServiceProtocols.VectorTileServer,
            "ogcfeatures" or "ogc-api-features" or "ogc-features" or "oaf" => ServiceProtocols.OgcFeatures,
            "ogc-api-maps" or "ogcapimaps" or "ogc-maps" => ServiceProtocols.OgcApiMaps,
            "ogc-api-tiles" or "ogcapitiles" or "ogc-tiles" => ServiceProtocols.OgcApiTiles,
            "ogc-api-coverages" or "ogcapicoverages" or "ogc-coverages" => ServiceProtocols.OgcApiCoverages,
            "ogc-api-processes" or "ogcapiprocesses" or "ogc-processes" => ServiceProtocols.OgcApiProcesses,
            "wfs" or "wfs20" or "wfs-2.0" => ServiceProtocols.Wfs20,
            "wms" => ServiceProtocols.Wms,
            "wmts" => ServiceProtocols.Wmts,
            "wcs" or "wcs20" => ServiceProtocols.Wcs,
            "odata" => ServiceProtocols.OData,
            "grpc" => ServiceProtocols.Grpc,
            "stac" => ServiceProtocols.Stac,
            "sensorthings" => ServiceProtocols.SensorThings,
            "terrain" => ServiceProtocols.Terrain,
            "elevation" => ServiceProtocols.Elevation,
            _ => null,
        };
    }

    private static ParseOutcome<IReadOnlyList<string>> ReadTokenList(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters,
        string key)
    {
        if (!parameters.TryGetValue(key, out var rawValues) || rawValues.Count == 0)
        {
            return new([], null);
        }

        var result = new List<string>();
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Length > PublicCatalogLimits.MaxTextLength)
                {
                    return new([], $"'{key}' values must be {PublicCatalogLimits.MaxTextLength} characters or fewer.");
                }

                if (!result.Contains(part, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(part);
                }

                if (result.Count > PublicCatalogLimits.MaxFacetValuesPerFilter)
                {
                    return new([], $"'{key}' accepts at most {PublicCatalogLimits.MaxFacetValuesPerFilter} values.");
                }
            }
        }

        return new(result, null);
    }

    private static ParseOutcome<PublicCatalogBbox?> ReadBbox(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(null, null);
        }

        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
        {
            return new(null, "'bbox' must be 'minX,minY,maxX,maxY'.");
        }

        var coords = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out coords[i])
                || !double.IsFinite(coords[i]))
            {
                return new(null, "'bbox' must contain four finite numbers.");
            }
        }

        if (coords[0] > coords[2] || coords[1] > coords[3])
        {
            return new(null, "'bbox' requires minX <= maxX and minY <= maxY.");
        }

        return new(new PublicCatalogBbox
        {
            MinX = coords[0],
            MinY = coords[1],
            MaxX = coords[2],
            MaxY = coords[3],
        }, null);
    }

    private static ParseOutcome<PublicCatalogTemporalRange?> ReadDatetime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(null, null);
        }

        var trimmed = raw.Trim();
        var slashIndex = trimmed.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex >= 0)
        {
            return ReadDatetimeInterval(trimmed, slashIndex);
        }

        var instant = ParseTimestamp(trimmed);
        return instant.HasValue
            ? new(new PublicCatalogTemporalRange(instant.Value, instant.Value), null)
            : new(null, "Invalid 'datetime' value; expected ISO-8601 instant or interval.");
    }

    private static ParseOutcome<PublicCatalogTemporalRange?> ReadDatetimeInterval(string trimmed, int slashIndex)
    {
        if (trimmed.IndexOf('/', slashIndex + 1) >= 0)
        {
            return new(null, "Invalid 'datetime' interval; expected 'start/end'.");
        }

        var start = ParseBound(trimmed[..slashIndex].Trim());
        var end = ParseBound(trimmed[(slashIndex + 1)..].Trim());
        if (!start.IsValid || !end.IsValid)
        {
            return new(null, "Invalid 'datetime' interval; expected ISO-8601 bounds or '..'.");
        }

        if (start.Value is null && end.Value is null)
        {
            return new(null, "Invalid 'datetime' interval; at least one bound must be specified.");
        }

        if (start.Value.HasValue && end.Value.HasValue && start.Value.Value > end.Value.Value)
        {
            return new(null, "'datetime' interval start must be on or before end.");
        }

        return new(new PublicCatalogTemporalRange(start.Value, end.Value), null);
    }

    private static ParseOutcome<DateTimeOffset?> ParseBound(string token)
    {
        if (token.Length == 0 || string.Equals(token, "..", StringComparison.Ordinal))
        {
            return new(null, null);
        }

        var parsed = ParseTimestamp(token);
        return parsed.HasValue ? new(parsed, null) : new(null, "Invalid timestamp.");
    }

    private static DateTimeOffset? ParseTimestamp(string token)
        => DateTimeOffset.TryParse(
            token,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var value)
            ? value
            : null;

    private static ParseOutcome<PublicCatalogSortOrder> ReadSortOrder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(PublicCatalogSortOrder.TitleAsc, null);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "title" or "+title" => new(PublicCatalogSortOrder.TitleAsc, null),
            "-title" => new(PublicCatalogSortOrder.TitleDesc, null),
            "-updated" or "updated" => new(PublicCatalogSortOrder.UpdatedDesc, null),
            "-created" or "created" => new(PublicCatalogSortOrder.CreatedDesc, null),
            _ => new(PublicCatalogSortOrder.TitleAsc, "'sort' must be one of title, -title, -updated, or -created."),
        };
    }

    private static ParseOutcome<int> ReadLimit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(PublicCatalogLimits.DefaultLimit, null);
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 1 || parsed > PublicCatalogLimits.MaxLimit)
        {
            return new(0, $"'limit' must be from 1 to {PublicCatalogLimits.MaxLimit}.");
        }

        return new(parsed, null);
    }
}
