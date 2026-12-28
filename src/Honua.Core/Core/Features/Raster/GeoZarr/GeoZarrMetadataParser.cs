// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

public static class GeoZarrMetadataParser
{
    public const int MaxMetadataBytes = 2 * 1024 * 1024;
    public const int MaxJsonDepth = 16;
    private const int MaxConventions = 32;

    private static readonly HashSet<string> SupportedConventionUuids = new(StringComparer.OrdinalIgnoreCase)
    {
        GeoZarrConventionIds.ProjUuid,
        GeoZarrConventionIds.SpatialUuid,
        GeoZarrConventionIds.MultiscalesUuid,
    };

    private static readonly HashSet<string> SupportedConventionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "proj",
        "spatial",
        "multiscales",
    };

    public static bool HasGeoZarrAttributes(JsonElement? attributes)
    {
        if (attributes is not { ValueKind: JsonValueKind.Object } root)
        {
            return false;
        }

        foreach (var property in root.EnumerateObject())
        {
            var name = property.Name;
            if (name is "zarr_conventions" or "multiscales" or "tile_matrix_set"
                || name.StartsWith("proj:", StringComparison.Ordinal)
                || name.StartsWith("spatial:", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static GeoZarrConventionsMetadata ParseJson(ReadOnlySpan<byte> utf8Json)
    {
        using var document = ParseBoundedDocument(utf8Json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                "GeoZarr metadata root must be a JSON object.");
        }

        if (root.TryGetProperty("zarr_format", out var formatEl)
            && formatEl.ValueKind == JsonValueKind.Number
            && formatEl.TryGetInt32(out var format)
            && format == 3
            && root.TryGetProperty("attributes", out var attrsEl)
            && attrsEl.ValueKind == JsonValueKind.Object)
        {
            return Parse(attrsEl);
        }

        return Parse(root);
    }

    private static JsonDocument ParseBoundedDocument(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length == 0 || utf8Json.Length > MaxMetadataBytes)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                $"GeoZarr metadata document size {utf8Json.Length} bytes is empty or exceeds {MaxMetadataBytes} bytes.");
        }

        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = MaxJsonDepth });
        try
        {
            return JsonDocument.ParseValue(ref reader);
        }
        catch (JsonException)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                "GeoZarr metadata document is malformed JSON or exceeds maximum nesting depth.");
        }
    }

    public static GeoZarrConventionsMetadata Parse(JsonElement attributes)
    {
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                "GeoZarr attributes must be a JSON object.");
        }

        var conventions = ParseConventions(attributes);
        var crs = GeoZarrCrsParser.Parse(attributes);
        var spatial = GeoZarrSpatialParser.Parse(attributes);
        var multiscales = GeoZarrMultiscalesParser.Parse(attributes);
        var explicitTms = GeoZarrTileMatrixSetParser.ParseExplicit(attributes, crs.ResolvedSrid);

        var parsed = new ParsedGeoZarrComponents
        {
            Conventions = conventions,
            Crs = crs,
            Spatial = spatial,
            Multiscales = multiscales,
        };
        ValidateDeclaredConventionContracts(parsed);

        return new GeoZarrConventionsMetadata
        {
            Conventions = conventions,
            Spatial = BuildSpatialReference(crs, spatial),
            Multiscales = multiscales,
            TileMatrixSet = explicitTms,
        };
    }

    private static GeoZarrSpatialReference BuildSpatialReference(ParsedGeoZarrCrs crs, ParsedGeoZarrSpatial spatial)
        => new()
        {
            ProjCode = crs.ProjCode,
            ProjWkt2 = crs.ProjWkt2,
            ProjJson = crs.ProjJson,
            ResolvedSrid = crs.ResolvedSrid,
            SpatialDimensions = spatial.Dimensions,
            AffineTransform = spatial.AffineTransform,
            SpatialBbox = spatial.Bbox,
            SpatialShape = spatial.Shape,
            Registration = spatial.Registration,
        };

    internal static GeoZarrConventionDeclaration[] ParseConventions(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("zarr_conventions", out var element))
        {
            return [];
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                "GeoZarr zarr_conventions must be a JSON array.");
        }

        if (element.GetArrayLength() > MaxConventions)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                $"GeoZarr zarr_conventions declares more than {MaxConventions} entries.");
        }

        var result = new List<GeoZarrConventionDeclaration>(element.GetArrayLength());
        foreach (var entry in element.EnumerateArray())
        {
            var declaration = ParseSingleConvention(entry);
            if (declaration is not null)
            {
                result.Add(declaration);
            }
        }

        return [.. result];
    }

    private static GeoZarrConventionDeclaration? ParseSingleConvention(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                "Each zarr_conventions entry must be an object.");
        }

        var declaration = new GeoZarrConventionDeclaration
        {
            Uuid = ReadOptionalString(entry, "uuid"),
            Name = ReadOptionalString(entry, "name"),
            SchemaUrl = ReadOptionalString(entry, "schema_url"),
            SpecUrl = ReadOptionalString(entry, "spec_url"),
            Description = ReadOptionalString(entry, "description"),
        };

        if (declaration.Uuid is null && declaration.Name is null && declaration.SchemaUrl is null)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                "Each zarr_conventions entry must declare uuid, name, or schema_url.");
        }

        if (IsSupportedConvention(declaration.Uuid, declaration.Name, declaration.SchemaUrl))
        {
            return declaration;
        }

        return ReadMustUnderstand(entry) ? ThrowUnsupportedConvention(declaration) : null;
    }

    private static GeoZarrConventionDeclaration ThrowUnsupportedConvention(GeoZarrConventionDeclaration declaration)
    {
        var label = declaration.Uuid ?? declaration.Name ?? declaration.SchemaUrl ?? "unknown";
        throw ZarrSupportMatrix.Reject(
            GeoZarrReasonCodes.UnsupportedConvention,
            $"Zarr store declares unsupported required convention '{label}'.");
    }

    private static bool IsSupportedConvention(string? uuid, string? name, string? schemaUrl)
    {
        if (uuid is not null)
        {
            return SupportedConventionUuids.Contains(uuid);
        }

        if (name is not null && SupportedConventionNames.Contains(name))
        {
            return true;
        }

        if (schemaUrl is not null)
        {
            return schemaUrl.Contains("/geo-proj/", StringComparison.OrdinalIgnoreCase)
                || schemaUrl.Contains("/spatial/", StringComparison.OrdinalIgnoreCase)
                || schemaUrl.Contains("/multiscales/", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool ReadMustUnderstand(JsonElement entry)
    {
        if (!entry.TryGetProperty("must_understand", out var flag))
        {
            return true;
        }

        if (flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return flag.GetBoolean();
        }

        throw ZarrSupportMatrix.Reject(
            GeoZarrReasonCodes.MalformedConvention,
            "GeoZarr convention must_understand flag must be a boolean.");
    }

    private readonly record struct ParsedGeoZarrComponents
    {
        public required GeoZarrConventionDeclaration[] Conventions { get; init; }

        public required ParsedGeoZarrCrs Crs { get; init; }

        public required ParsedGeoZarrSpatial Spatial { get; init; }

        public GeoZarrMultiscales? Multiscales { get; init; }
    }

    private static void ValidateDeclaredConventionContracts(ParsedGeoZarrComponents parsed)
    {
        var declaresProj = parsed.Conventions.Any(IsProjConvention);
        var declaresSpatial = parsed.Conventions.Any(IsSpatialConvention);
        var declaresMultiscales = parsed.Conventions.Any(IsMultiscalesConvention);

        if (declaresProj && parsed.Crs.ProjCode is null && parsed.Crs.ProjWkt2 is null && parsed.Crs.ProjJson is null)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidCrs,
                "GeoZarr proj convention requires at least one of proj:code, proj:wkt2, or proj:projjson.");
        }

        if (declaresSpatial && parsed.Spatial.Dimensions.Length != 2)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidSpatial,
                "GeoZarr spatial convention requires spatial:dimensions.");
        }

        if (declaresMultiscales && parsed.Multiscales is null)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "GeoZarr multiscales convention requires a multiscales attribute.");
        }
    }

    private static bool IsProjConvention(GeoZarrConventionDeclaration convention)
        => string.Equals(convention.Uuid, GeoZarrConventionIds.ProjUuid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(convention.Name, "proj", StringComparison.OrdinalIgnoreCase);

    private static bool IsSpatialConvention(GeoZarrConventionDeclaration convention)
        => string.Equals(convention.Uuid, GeoZarrConventionIds.SpatialUuid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(convention.Name, "spatial", StringComparison.OrdinalIgnoreCase);

    private static bool IsMultiscalesConvention(GeoZarrConventionDeclaration convention)
        => string.Equals(convention.Uuid, GeoZarrConventionIds.MultiscalesUuid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(convention.Name, "multiscales", StringComparison.OrdinalIgnoreCase);

    private static string? ReadOptionalString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.MalformedConvention,
                $"GeoZarr zarr_conventions property '{property}' must be a non-empty string.");
        }

        return el.GetString()!.Trim();
    }
}
