// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader : IPagedRawGeoServicesFeatureStore
{
    public async Task<PagedQueryResult<RawGeoServicesFeature>> QueryGeoServicesRawPointPageAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        _ = layerId;
        if (query.Distinct)
        {
            throw new NotSupportedException(
                "Distinct raw GeoServices point pages are not supported for source-backed PostGIS layers.");
        }

        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        var probeLimit = query.Limit is >= 0 and < int.MaxValue;
        var sql = BuildRawPointSelect(query, probeLimit);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // Eligibility uses the caller's page size, not the probe row. A caller-owned
        // transaction would retain SET LOCAL beyond this page, so it keeps one command.
        if (connection.Transaction is null && ShouldUseSerialSpatialPlan(query))
        {
            await using var batch = CreateRawPointSpatialReadBatch(connection, sql, query);
            return await ReadRawPointSpatialBatchAsync(batch, GetRawPointPage(query, connection.Connection), cancellationToken)
                .ConfigureAwait(false);
        }

        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_raw_points");
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        return await ReadRawPointRowsAsync(ownedReader.Reader, GetRawPointPage(query, connection.Connection), cancellationToken).ConfigureAwait(false);
    }

    private async Task<PagedQueryResult<RawGeoServicesFeature>> ReadRawPointSpatialBatchAsync(
        NpgsqlBatch batch, RawPointPage page, CancellationToken cancellationToken)
    {
        try
        {
            await using var scoped = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await scoped.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The scoped planner batch did not return raw point results.");
            }

            return await ReadRawPointRowsAsync(scoped, page, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (IsPossibleSchemaDrift(exception))
        {
            await ThrowIfSchemaDriftAsync(
                exception, new SchemaDriftProbe(batch.Connection!, batch.Transaction), cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private enum RawAttributeFormat { Text, Utf8 }

    private readonly record struct RawPointRowRead
    {
        public required RawGeoServicesFeature Feature { get; init; }

        public bool GeometryOmitted { get; init; }
    }

    private readonly record struct RawPointPage(int Limit, RawAttributeFormat Format, int OutputSrid)
    {
        private const int MaxInitialCapacity = 1024;
        private const int UnboundedInitialCapacity = 16;

        public int InitialCapacity => Limit == int.MaxValue
            ? UnboundedInitialCapacity
            : Math.Min(Limit, MaxInitialCapacity);
    }

    // A multiplexed connection is bound to a physical session only after the reader opens.
    private RawPointPage GetRawPointPage(FeatureQuery query, NpgsqlConnection connection)
    {
        // Only opt in on UTF-8 connections. A text client using another encoding
        // still needs Npgsql to decode each value before JSON serialization.
        return new RawPointPage(
            query.Limit is >= 0 ? query.Limit.Value : int.MaxValue,
            query.PreferUtf8PointAttributes &&
            connection.PostgresParameters.TryGetValue("client_encoding", out var encoding) &&
            string.Equals(encoding, "UTF8", StringComparison.OrdinalIgnoreCase)
                ? RawAttributeFormat.Utf8
                : RawAttributeFormat.Text,
            query.OutputSrid ?? _advertisedSrid);
    }

    private async Task<PagedQueryResult<RawGeoServicesFeature>> ReadRawPointRowsAsync(
        NpgsqlDataReader reader, RawPointPage page, CancellationToken cancellationToken)
    {
        var features = ImmutableArray.CreateBuilder<RawGeoServicesFeature>(page.InitialCapacity);
        var hasMoreResults = false;
        var omittedGeometryCount = 0L;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // Decode the probe as well so a missing source key still raises schema drift.
            var row = ReadRawPoint(reader, page.Format);
            if (features.Count == page.Limit)
            {
                hasMoreResults = true;
                continue;
            }

            if (row.GeometryOmitted)
            {
                omittedGeometryCount++;
            }

            // Stop growth at the page size so a full page can transfer its backing array.
            if (features.Count == features.Capacity)
            {
                features.Capacity = (int)Math.Min(page.Limit, 2L * features.Count);
            }

            features.Add(row.Feature);
        }

        ReportOmittedGeometries(omittedGeometryCount, page.OutputSrid);
        return PagedQueryResult<RawGeoServicesFeature>.Create(features.DrainToImmutable(), hasMoreResults);
    }

    private SqlBuilder BuildRawPointSelect(FeatureQuery query, bool probeLimit)
    {
        var sql = new SqlBuilder();
        var attributesSelect = query.ExcludeAttributes
            ? "NULL::text"
            : $"({BuildRawPointAttributesExpression(query, sql)})::text";
        var publicIdSelect = BuildRawPointPublicIdSelect(query, sql);
        var pointGuard = _geometryColumn is not null && !query.ExcludeGeometry
            ? TryBuildGeometryGuardParts(query, new(FiniteGeometrySql.IsFinitePoint) { PointsOnly = true })
            : null;
        var isPointCondition = $"GeometryType({_geometryColumn}::geometry) = 'POINT'";
        // The binary PostgreSQL point carries both doubles. Evaluate the finite
        // checks and optional coordinate transformation once per returned point.
        var coordinates = pointGuard is not { } guard
            ? "NULL::pg_catalog.point"
            : $"CASE WHEN {isPointCondition} THEN {FiniteGeometrySql.OmittedPointUnless(guard.Column, guard.Condition, $"({guard.Expression})::pg_catalog.point")} END";

        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT {_primaryKeyColumn}::bigint AS objectid,
                   {publicIdSelect} AS public_id,
                   {attributesSelect} AS attributes,
                   {coordinates} AS xy
            """);

        if (query.Limit.HasValue || query.Offset.HasValue || IsNearestNeighborQuery(query))
        {
            // Page the source columns first, then project coordinates for that page only.
            AppendPagedFeatureSource(sql, query, probeLimit);
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, $" FROM {BuildFeatureSource(query, sql)}");
            AppendFilter(sql, query);
            AppendOrderBy(sql, query);
        }

        return sql;
    }

    private string BuildRawPointAttributesExpression(FeatureQuery query, SqlBuilder sql)
    {
        if (!string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
        {
            return BuildAttributesJsonbExpression(query, sql);
        }

        var fields = GetStatementAttributeFields(sql, query);
        if (fields.Length == 0)
        {
            return "'{}'::jsonb";
        }

        // Aliases in a record must be unambiguous and fit PostgreSQL's identifier
        // and column limits. The key/value builder has neither restriction.
        if (fields.Length > 1600 || fields.Any(field => !SqlIdentifier.IsQuotableIdentifier(field.Name)) ||
            fields.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
        {
            return BuildAttributesJsonbExpression(fields, useMapping: true, sql.AddParameter);
        }

        // GeoServices rewrites each property. The OGC record path needs the
        // original JSONB text, including whitespace. Keep nested JSON canonical.
        if (!query.PreferRecordPointAttributes &&
            fields.All(field => field.Type != MetadataV2FieldType.Json && Ascii.IsValid(field.Name)))
        {
            return BuildCompactPointAttributes(fields, DirectPageSourceType(query, fields));
        }

        if (!query.PreferRecordPointAttributes && fields.Length <= MaxJsonbBuildObjectPairs)
        {
            return BuildAttributesJsonbExpression(fields, useMapping: true, sql.AddParameter);
        }

        var columns = string.Join(", ", fields.Select(field =>
            $"{ColumnValueExpression(field)} AS {SqlIdentifier.QuoteIdentifier(field.Name)}"));
        return $"(SELECT pg_catalog.to_jsonb(__honua_properties.*) FROM (SELECT {columns}) AS __honua_properties)";
    }

    private string? DirectPageSourceType(FeatureQuery query, MetadataV2Field[] fields)
    {
        // A direct page preserves the physical column types. Branch and deep seek
        // pages can involve a UNION. Whole-row and system columns are not fields
        // of the relation's composite type, and decimals use an explicit cast.
        if (!_mapping.IsSourceBacked || _mapping.IsSqlQuery || string.IsNullOrWhiteSpace(_mapping.SchemaName) ||
            query.VersionContext is { IsDefault: false } || query.Limit is not > 0 ||
            query.Offset is >= MinKeySeekOffset)
        {
            return null;
        }

        var table = _mapping.TableName.Trim();
        return fields.Any(field => field.Type == MetadataV2FieldType.Decimal ||
            SourceColumnOf(field) == table ||
            SourceColumnOf(field) is "ctid" or "tableoid" or "xmin" or "xmax" or "cmin" or "cmax")
            ? null
            : _qualifiedTableName;
    }

    private static string BuildCompactPointAttributes(MetadataV2Field[] fields, string? sourceType)
    {
        // JSONB emits short keys first, then compares bytes. For ASCII keys
        // length and ordinal comparison give the same order without encoding.
        var columns = new List<string>(fields.Length);
        var types = new List<string>(fields.Length);
        foreach (var field in fields.OrderBy(field => field.Name.Length).ThenBy(field => field.Name, StringComparer.Ordinal))
        {
            var name = SqlIdentifier.QuoteIdentifier(field.Name);
            var value = ColumnValueExpression(field);
            if (field.Type is MetadataV2FieldType.Float or MetadataV2FieldType.Double)
            {
                // Preserve JSONB number formatting even for exponent notation.
                value = $"pg_catalog.to_jsonb({value})";
            }
            else
            {
                types.Add(sourceType is null
                    ? $"pg_catalog.pg_typeof(__honua_properties.{name})"
                    : $"pg_catalog.pg_typeof((NULL::{sourceType}).{value})");
            }

            columns.Add($"{value} AS {name}");
        }

        var safe = BuildCompactPointTypeCheck(types, sourceType);
        return $"""
            (SELECT CASE WHEN {safe}
                THEN pg_catalog.row_to_json(__honua_properties.*)::text
                ELSE pg_catalog.to_jsonb(__honua_properties.*)::text END
             FROM (SELECT {string.Join(", ", columns)}) AS __honua_properties)
            """;
    }

    private static string BuildCompactPointTypeCheck(List<string> types, string? sourceType)
    {
        // Physical column types can change behind a prepared query. Check the
        // actual types and fall back for anything requiring JSONB normalization.
        var safe = types.Count == 0 ? "TRUE" : $"""
            ARRAY[{string.Join(", ", types)}] OPERATOR(pg_catalog.<@) ARRAY[
                'pg_catalog.int2'::pg_catalog.regtype, 'pg_catalog.int4'::pg_catalog.regtype,
                'pg_catalog.int8'::pg_catalog.regtype, 'pg_catalog.bool'::pg_catalog.regtype,
                'pg_catalog.text'::pg_catalog.regtype, 'pg_catalog.varchar'::pg_catalog.regtype,
                'pg_catalog.bpchar'::pg_catalog.regtype, 'pg_catalog.date'::pg_catalog.regtype,
                'pg_catalog.timestamp'::pg_catalog.regtype, 'pg_catalog.timestamptz'::pg_catalog.regtype]
            """;
        if (sourceType is not null && types.Count > 0)
        {
            // An uncorrelated scalar subquery checks the live row type once per
            // statement without reading a second row or any unrequested column.
            return $"(SELECT {safe})";
        }

        return safe;
    }

    // The GeoServices writer emits a null public id as the numeric object id. A public id that
    // is the storage primary key takes that path. Any other field is projected as a JSON scalar
    // so a string object id keeps its stored type.
    private string BuildRawPointPublicIdSelect(FeatureQuery query, SqlBuilder sql)
    {
        var name = query.PublicIdAttributeName;
        var field = _resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(name) ||
            name.Equals(_mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(_primaryIdFieldName, StringComparison.OrdinalIgnoreCase) ||
            (field == null && IsObjectIdField(name)))
        {
            return "NULL::text";
        }

        if (!string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
        {
            var jsonbAccessor = ValidateAndQuoteIdentifier(_mapping.AttributesColumn);
            return $"({jsonbAccessor} -> {sql.AddParameter(name)}::text)::text";
        }

        return $"to_jsonb({ResolveColumnExpression(name, sql)})::text";
    }

    private RawPointRowRead ReadRawPoint(NpgsqlDataReader reader, RawAttributeFormat format)
    {
        var id = ReadKey(reader);
        var publicIdJson = reader.IsDBNull(1) ? null : reader.GetString(1);
        string? attributesJson = null;
        ReadOnlyMemory<byte> utf8Attributes = default;
        if (!reader.IsDBNull(2))
        {
            if (format == RawAttributeFormat.Utf8)
            {
                utf8Attributes = reader.GetFieldValue<byte[]>(2);
            }
            else
            {
                attributesJson = reader.GetString(2);
            }
        }

        NpgsqlTypes.NpgsqlPoint? point = reader.IsDBNull(3) ? null : reader.GetFieldValue<NpgsqlTypes.NpgsqlPoint>(3);
        var geometryOmitted = false;
        if (point is { } candidate && (!double.IsFinite(candidate.X) || !double.IsFinite(candidate.Y)))
        {
            point = null;
            geometryOmitted = true;
        }

        var feature = new RawGeoServicesFeature
        {
            Id = id,
            PublicIdJson = publicIdJson,
            AttributesJson = attributesJson,
            Utf8Attributes = utf8Attributes,
            X = point?.X,
            Y = point?.Y
        };
        return new RawPointRowRead { Feature = feature, GeometryOmitted = geometryOmitted };
    }
}
