// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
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
        var probeLimit = query.Limit is > 0 and < int.MaxValue;
        var features = await ReadRawPointsAsync(query, probeLimit, cancellationToken).ConfigureAwait(false);
        if (features.Count == 0)
        {
            return PagedQueryResult<RawGeoServicesFeature>.Empty();
        }

        var hasMoreResults = probeLimit && features.Count > query.Limit!.Value;
        if (hasMoreResults)
        {
            features.RemoveAt(features.Count - 1);
        }

        return PagedQueryResult<RawGeoServicesFeature>.Create(features.ToImmutableArray(), hasMoreResults);
    }

    private async Task<List<RawGeoServicesFeature>> ReadRawPointsAsync(
        FeatureQuery query, bool probeLimit, CancellationToken cancellationToken)
    {
        var features = new List<RawGeoServicesFeature>(
            query.Limit is > 0 and < int.MaxValue ? query.Limit.Value + 1 : 16);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (query.PreferNativePointAttributes &&
            (connection.Transaction is not null || System.Transactions.Transaction.Current is not null))
        {
            // A stale result descriptor would abort the caller's transaction.
            query = query with { PreferNativePointAttributes = false };
        }

        var sql = BuildRawPointSelect(query, probeLimit);
        const string operation = "storage_mapped_raw_points";
        // Eligibility uses the caller's page size, not the probe row. A caller-owned
        // transaction would retain SET LOCAL beyond this page, so it keeps one command.
        if (connection.Transaction is null && ShouldUseSerialSpatialPlan(query))
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await using var batch = CreateRawPointSpatialReadBatch(connection, sql, query);
                    await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("The scoped planner batch did not return raw point results.");
                    }

                    await AddRawPointsAsync(sql, reader, features, cancellationToken).ConfigureAwait(false);
                    if (attempt > 0)
                    {
                        PostgresCachedPlanHealer.RecordHealOutcome(operation, "healed");
                    }

                    return features;
                }
                catch (PostgresException exception) when (attempt == 0 && sql.NativeAttributeNames.Length > 0 &&
                    features.Count == 0 && !cancellationToken.IsCancellationRequested && CanHealStorageMappedSelect(connection, exception))
                {
                    // Only a top-level plan revalidation failure precedes row execution.
                    // The failed batch has been disposed, including its implicit transaction.
                    cancellationToken.ThrowIfCancellationRequested();
                    PostgresCachedPlanHealer.HealConnection(connection.Connection, _planHealContext, operation);
                    sql = BuildRawPointSelect(query with { PreferNativePointAttributes = false }, probeLimit);
                }
                catch (Exception exception) when (attempt > 0 && exception is not OutOfMemoryException)
                {
                    PostgresCachedPlanHealer.RecordHealOutcome(operation, "retry_failed");
                    throw;
                }
            }
        }

        var readRequest = CreateCachedPlanReadRequest(connection, sql, operation);
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        await AddRawPointsAsync(sql, ownedReader.Reader, features, cancellationToken).ConfigureAwait(false);
        return features;
    }

    private async Task AddRawPointsAsync(
        SqlBuilder sql, NpgsqlDataReader reader, List<RawGeoServicesFeature> features, CancellationToken cancellationToken)
    {
        var native = BindNativeAttributeDecoder(sql, reader);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            features.Add(ReadRawPoint(reader, native));
        }
    }

    private SqlBuilder BuildRawPointSelect(FeatureQuery query, bool probeLimit)
    {
        var sql = new SqlBuilder();
        // Five fixed columns leave room for at most 1659 additional result columns.
        var native = query.PreferNativePointAttributes ? BuildNativeAttributesProjection(query, sql, maxNativeFields: 1659) : null;
        var attributesSelect = query.ExcludeAttributes
            ? "NULL::text"
            : $"({native ?? BuildAttributesJsonbExpression(query, sql)})::text";
        var publicIdSelect = BuildRawPointPublicIdSelect(query, sql);
        var geometryExpression = BuildGeometryExpression(query);
        var xSelect = _geometryColumn == null
            ? "NULL::double precision"
            : $"CASE WHEN GeometryType({geometryExpression}) = 'POINT' THEN ST_X({geometryExpression}) ELSE NULL END";
        var ySelect = _geometryColumn == null
            ? "NULL::double precision"
            : $"CASE WHEN GeometryType({geometryExpression}) = 'POINT' THEN ST_Y({geometryExpression}) ELSE NULL END";

        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT {_primaryKeyColumn}::bigint AS objectid,
                   {publicIdSelect} AS public_id,
                   {attributesSelect} AS attributes,
                   {xSelect} AS x,
                   {ySelect} AS y{BuildNativeAttributeSelect(sql)}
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

    private RawGeoServicesFeature ReadRawPoint(NpgsqlDataReader reader, NativeAttributeDecoder? native)
    {
        var id = ReadKey(reader);
        var publicIdJson = reader.IsDBNull(1) ? null : reader.GetString(1);
        var attributesJson = native?.HasJsonFallback == false || reader.IsDBNull(2) ? null : reader.GetString(2);
        double? x = reader.IsDBNull(3) ? null : reader.GetDouble(3);
        double? y = reader.IsDBNull(4) ? null : reader.GetDouble(4);
        var feature = RawGeoServicesFeature.Create(id, publicIdJson, attributesJson, x, y);
        if (native is null)
        {
            return feature;
        }

        var attributes = new Dictionary<string, object?>(reader.FieldCount - native.FirstOrdinal, StringComparer.OrdinalIgnoreCase);
        native.ReadInto(reader, attributes);
        return feature with { NativeAttributes = attributes };
    }
}
