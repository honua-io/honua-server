// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.GeoServicesRest.Features.FeatureStore.Services;

internal static class GeoServicesRestQueryParameters
{
    public static string BuildFeatureQueryUrl(
        string serviceUrl,
        int layerId,
        FeatureQuery query,
        string? token = null)
    {
        var builder = new StringBuilder();
        builder.Append(serviceUrl).Append('/').Append(layerId).Append("/query?f=json");
        AppendCommonQueryParameters(builder, query);
        AppendOutFields(builder, query);
        // GSR warns that geometry is unreliable alongside returnDistinctValues.
        // Distinct federated reads and ExcludeGeometry queries therefore request attribute rows only.
        AppendReturnGeometry(builder, returnGeometry: !query.Distinct && !query.ExcludeGeometry);
        AppendOutSr(builder, query);
        AppendOrderBy(builder, query);
        AppendPaging(builder, query);
        AppendDistinct(builder, query);
        return builder.ToString();
    }

    public static string BuildCountUrl(
        string serviceUrl,
        int layerId,
        FeatureQuery query,
        string? token = null)
    {
        var builder = new StringBuilder();
        builder.Append(serviceUrl).Append('/').Append(layerId).Append("/query?f=json&returnCountOnly=true");
        AppendCommonQueryParameters(builder, query);
        if (query.Distinct)
        {
            AppendOutFields(builder, query);
            AppendReturnGeometry(builder, returnGeometry: false);
            AppendDistinct(builder, query);
        }

        return builder.ToString();
    }

    public static string BuildExtentUrl(
        string serviceUrl,
        int layerId,
        FeatureQuery query,
        string? token = null)
    {
        var builder = new StringBuilder();
        builder.Append(serviceUrl).Append('/').Append(layerId).Append("/query?f=json&returnExtentOnly=true");
        AppendCommonQueryParameters(builder, query);
        AppendOutSr(builder, query);
        return builder.ToString();
    }

    public static string BuildObjectIdsUrl(
        string serviceUrl,
        int layerId,
        FeatureQuery query,
        string? token = null)
    {
        var builder = new StringBuilder();
        builder.Append(serviceUrl).Append('/').Append(layerId).Append("/query?f=json&returnIdsOnly=true");
        AppendCommonQueryParameters(builder, query);
        // Say so explicitly: an ids-only read must never ask the upstream for geometry.
        AppendReturnGeometry(builder, returnGeometry: false);
        AppendOrderBy(builder, query);
        // GSR honors resultOffset/resultRecordCount on returnIdsOnly requests,
        // so paging must be applied here to match the feature-query path.
        AppendPaging(builder, query);
        return builder.ToString();
    }

    public static string BuildLayerMetadataUrl(string serviceUrl, int layerId, string? token = null)
    {
        var builder = new StringBuilder();
        builder.Append(serviceUrl).Append('/').Append(layerId).Append("?f=json");
        return builder.ToString();
    }

    public static string? BuildAuthorizationHeader(string? token)
        => string.IsNullOrWhiteSpace(token) ? null : $"Bearer {token}";

    private static void AppendCommonQueryParameters(StringBuilder builder, FeatureQuery query)
    {
        ValidateSupportedQueryFeatures(query);

        var whereClause = ResolveWhereClause(query);
        AppendEncoded(builder, "where", whereClause);

        if (query.ObjectIds is { Length: > 0 } objectIds)
        {
            if (objectIds.Length > 2000)
            {
                throw new NotSupportedException(
                    $"ArcGIS REST federated provider cannot forward more than 2000 object IDs in a single GET request " +
                    $"(requested {objectIds.Length}). Chunk the request into batches of at most 2000 object IDs.");
            }

            var joined = string.Join(',', objectIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
            AppendEncoded(builder, "objectIds", joined);
        }

        if (query.SpatialFilter is { } spatial && spatial.IsSimpleEnvelope)
        {
            AppendSpatialEnvelope(builder, spatial);
        }
    }

    private static void ValidateSupportedQueryFeatures(FeatureQuery query)
    {
        // Unsupported query aspects must fail loudly rather than return over-broad results.
        // The federated provider cannot translate parameterized SQL fragments or temporal
        // filters into the GeoServices REST wire format; returning unfiltered data would expose
        // rows the caller expected to be filtered.
        if (query.EnforcedSqlFilter is not null)
        {
            throw new NotSupportedException(
                "ArcGIS REST federated provider does not support EnforcedSqlFilter. " +
                "Layers with server-enforced definition or security filters cannot be federated via this provider.");
        }

        if (query.EnforcedMaskedFields is { IsDefaultOrEmpty: false })
        {
            throw new NotSupportedException(
                "Field masks (EnforcedMaskedFields) are not supported by the GeoServices REST federated provider. " +
                "Configure field-mask policies only on Postgres layers, or remove the field masks targeting this layer.");
        }

        if (query.TextSearch is not null)
        {
            throw new NotSupportedException(
                "GeoServices REST federated provider does not support TextSearch queries on this path.");
        }

        // FeatureServer always attaches a SqlFilter that is the translation of the
        // caller's where clause. When that fragment is only the where clause, forward
        // Where and do not reject the request. A fragment that also carries time or
        // object ids (SqlFilterSupplementsWhere), or a fragment with no Where to
        // forward, cannot be expressed on this wire and must fail closed.
        if (query.SqlFilter is not null &&
            (string.IsNullOrWhiteSpace(query.Where) || query.SqlFilterSupplementsWhere))
        {
            throw new NotSupportedException(
                "ArcGIS REST federated provider does not support a SqlFilter that is not fully represented by Where. " +
                "Time filters and object-id predicates folded only into SqlFilter cannot be forwarded.");
        }

        if (query.AfterFeatureId is not null)
        {
            throw new NotSupportedException(
                "The federated GeoServices REST provider does not support continuing a page after a feature id.");
        }

        if (query.TemporalFilter is not null)
        {
            throw new NotSupportedException(
                "ArcGIS REST federated provider does not support TemporalFilter on this path. " +
                "Temporal queries against federated ArcGIS layers are not yet implemented.");
        }

        if (query.VersionContext is { IsDefault: false } version)
        {
            var versionLabel = string.IsNullOrWhiteSpace(version.VersionName)
                ? version.VersionId?.ToString("D", CultureInfo.InvariantCulture) ?? "non-default"
                : version.VersionName;
            throw new NotSupportedException(
                $"Versioned queries (gdbVersion='{versionLabel}') are not supported by the GeoServices REST federated provider. " +
                "Query the default version or use a PostGIS-backed layer.");
        }

        if (query.SpatialFilter is { IsSimpleEnvelope: false } unsupportedSpatial)
        {
            // Non-envelope geometries (polygons, polylines, points) and non-intersects
            // spatial relationships cannot be silently dropped — the caller would receive
            // results as if no spatial filter were applied, returning over-broad data.
            // Distance-based (WithinDistance/BeyondDistance) and KNN filters are also
            // not forwarded. Throw so the caller gets a clear error rather than wrong results.
            throw new NotSupportedException(
                $"ArcGIS REST federated provider does not support '{unsupportedSpatial.SpatialRelationship}' " +
                "with a non-envelope geometry. Only axis-aligned envelope filters (IsSimpleEnvelope=true) are " +
                "forwarded to the upstream service on this path.");
        }
    }

    private static void AppendSpatialEnvelope(StringBuilder builder, SpatialFilter spatial)
    {
        // Reject distance, nearest-neighbor, and relation filters before reading the
        // envelope so a simple envelope cannot silently become esriSpatialRelIntersects.
        var spatialRel = ResolveEnvelopeSpatialRel(spatial.SpatialRelationship);
        if (spatial.EnvelopeMinX is not double minX
            || spatial.EnvelopeMinY is not double minY
            || spatial.EnvelopeMaxX is not double maxX
            || spatial.EnvelopeMaxY is not double maxY)
        {
            throw new ArgumentException("An envelope filter needs all four envelope coordinates.", nameof(spatial));
        }

        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
        {
            throw new ArgumentException("Envelope coordinates must be finite numbers.", nameof(spatial));
        }

        var geometry = string.Create(CultureInfo.InvariantCulture, $"{minX},{minY},{maxX},{maxY}");
        AppendEncoded(builder, "geometry", geometry);
        AppendEncoded(builder, "geometryType", "esriGeometryEnvelope");
        AppendEncoded(builder, "spatialRel", spatialRel);

        if (spatial.Srid is int srid && srid > 0)
        {
            AppendEncoded(builder, "inSR", srid.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string ResolveEnvelopeSpatialRel(SpatialRelationship relationship) => relationship switch
    {
        SpatialRelationship.Intersects => "esriSpatialRelIntersects",
        SpatialRelationship.EnvelopeIntersects => "esriSpatialRelEnvelopeIntersects",
        SpatialRelationship.Contains => "esriSpatialRelContains",
        SpatialRelationship.Within => "esriSpatialRelWithin",
        SpatialRelationship.Crosses => "esriSpatialRelCrosses",
        SpatialRelationship.Touches => "esriSpatialRelTouches",
        SpatialRelationship.Overlaps => "esriSpatialRelOverlaps",
        SpatialRelationship.Disjoint => "esriSpatialRelDisjoint",
        _ => throw new NotSupportedException(
            $"ArcGIS REST federated provider does not support spatial relationship '{relationship}' " +
            "for an envelope filter. Distance, nearest-neighbor, and relation filters are not forwarded.")
    };

    private static void AppendOutFields(StringBuilder builder, FeatureQuery query)
    {
        if (query.ExcludeAttributes)
        {
            AppendEncoded(builder, "outFields", string.Empty);
            return;
        }

        if (query.OutFields is { IsDefault: false } fields)
        {
            var joined = fields.IsEmpty ? string.Empty : string.Join(',', fields);
            AppendEncoded(builder, "outFields", joined);
            return;
        }

        AppendEncoded(builder, "outFields", "*");
    }

    private static void AppendOrderBy(StringBuilder builder, FeatureQuery query)
    {
        if (query.OrderBy is not { Length: > 0 } orderBy)
        {
            return;
        }

        // OrderBy field identifiers must remain SQL identifiers and cannot be
        // URL-escaped into safety, so a blank field would emit a malformed
        // " ASC" token that the upstream server rejects with an opaque 400.
        // Reject it here with a clear message, mirroring the explicit validation
        // applied to spatial filters and distinct.
        if (orderBy.Any(clause => string.IsNullOrWhiteSpace(clause.Field)))
        {
            throw new NotSupportedException(
                "ArcGIS REST provider cannot forward an order-by clause with an empty or whitespace field name.");
        }

        var clauses = string.Join(',', orderBy.Select(c => $"{c.Field} {(c.Ascending ? "ASC" : "DESC")}"));
        AppendEncoded(builder, "orderByFields", clauses);
    }

    private static void AppendPaging(StringBuilder builder, FeatureQuery query)
    {
        if (query.Offset is int offset && offset > 0)
        {
            AppendEncoded(builder, "resultOffset", offset.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Limit is int limit && limit > 0)
        {
            AppendEncoded(builder, "resultRecordCount", limit.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void AppendDistinct(StringBuilder builder, FeatureQuery query)
    {
        if (query.Distinct)
        {
            AppendEncoded(builder, "returnDistinctValues", "true");
        }
    }

    private static void AppendReturnGeometry(StringBuilder builder, bool returnGeometry)
    {
        AppendEncoded(builder, "returnGeometry", returnGeometry ? "true" : "false");
    }

    private static void AppendOutSr(StringBuilder builder, FeatureQuery query)
    {
        if (query.OutputSrid is int outSrid && outSrid > 0)
        {
            AppendEncoded(builder, "outSR", outSrid.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void AppendEncoded(StringBuilder builder, string key, string value)
    {
        builder.Append('&').Append(key).Append('=').Append(Uri.EscapeDataString(value));
    }

    private static string ResolveWhereClause(FeatureQuery query)
    {
        // The federated provider intentionally forwards the canonical WHERE
        // clause as-is. The GeoServices REST WHERE syntax is the same lingua
        // franca on both sides of the call.
        if (!string.IsNullOrWhiteSpace(query.Where))
        {
            return query.Where!;
        }

        return "1=1";
    }
}
