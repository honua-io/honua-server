// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureExport;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// FlatGeobuf / Geobuf output for source-backed (provider-routed) PostGIS layers.
// The canonical PostgresFeatureStoreRefactored reader implements
// both markers against the shared 'features' table; this storage-mapped reader is the
// production read path for any layer compiled through the Metadata v2 compat snapshot.
//
// FlatGeobuf uses the canonical feature SELECT and the shared managed writer because
// the PostGIS aggregate corrupts nullable property indices and temporal values.
// Geobuf remains a PostGIS aggregate over a row whose geometry column carries the
// name passed as the final argument; we build an inner SELECT projecting objectid, the
// (optionally reprojected) geometry as a real geometry column, and each requested
// attribute as a typed column — mirroring FeatureQueryBuilder.BuildEncodedBinaryQuery on
// the native path — then aggregate it with ST_AsGeobuf, honoring the
// jsonb attributes projection, layer discriminator, output SRID, filters and paging.
internal sealed partial class PostgresStorageMappedFeatureReader : IFlatGeobufFeatureStore, IGeobufFeatureStore
{
    public async Task<byte[]?> QueryFlatGeobufAsyncCore(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        var features = await ExecuteFeatureQueryAsync(query, cancellationToken).ConfigureAwait(false);
        return FlatGeobufFeatureWriter.Write(features, new FlatGeobufFeatureWriter.ExportOptions
        {
            Resource = _resource,
            Query = query,
            ProjectedFields = ResolveAttributeFields(query),
            OutputSrid = query.OutputSrid ?? _advertisedSrid,
            ResolvedPrimaryIdName = _primaryIdFieldName
        }, cancellationToken);
    }

    public async Task<byte[]?> QueryGeobufAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken = default)
    {
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        if (_geometryColumn == null)
        {
            return null;
        }

        var sql = BuildEncodedBinarySelect(FeatureQueryEncoding.GeobufEncoder, includeIndex: false, query);
        return await ExecuteEncodedBinaryQueryAsync(sql, cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]?> ExecuteEncodedBinaryQueryAsync(
        SqlBuilder sql,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_encoded");
        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
        {
            return null;
        }

        return reader.GetFieldValue<byte[]>(0);
    }

    private SqlBuilder BuildEncodedBinarySelect(string encoderFunction, bool includeIndex, FeatureQuery query)
    {
        var sql = new SqlBuilder();
        var geometryExpression = encoderFunction == FeatureQueryEncoding.GeobufEncoder
            ? FeatureQueryEncoding.GeobufGeometry(BuildGeometryExpression(query))
            : BuildGeometryExpression(query);
        var indexArgument = includeIndex ? ", true" : string.Empty;

        sql.Append(CultureInfo.InvariantCulture, $"SELECT {encoderFunction}(q{indexArgument}, '{FeatureQueryEncoding.GeometryColumn}') FROM (SELECT ");
        sql.Append(CultureInfo.InvariantCulture, $"{_primaryKeyColumn}::bigint AS {ValidateAndQuoteIdentifier(_encodedPrimaryIdName)}");
        sql.Append(CultureInfo.InvariantCulture, $", {geometryExpression} AS {ValidateAndQuoteIdentifier(FeatureQueryEncoding.GeometryColumn)}");
        AppendEncodedBinaryAttributeColumns(sql, query);
        sql.Append(CultureInfo.InvariantCulture, $" FROM {BuildFeatureSource(query, sql)}");
        AppendFilter(sql, query);
        AppendOrderBy(sql, query);
        AppendPagination(sql, query);
        sql.Append(CultureInfo.InvariantCulture, ") q");
        return sql;
    }

    private void AppendEncodedBinaryAttributeColumns(SqlBuilder sql, FeatureQuery query)
    {
        if (query.ExcludeAttributes)
        {
            return;
        }

        foreach (var field in ResolveAttributeFields(query))
        {
            // The encoded row already projects the resource's primary identifier.
            if (string.Equals(field.Name, _encodedPrimaryIdName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            sql.Append(CultureInfo.InvariantCulture, $", {BuildEncodedBinaryAttributeExpression(field, sql)} AS {QuoteAttributeFieldAlias(field.Name)}");
        }
    }

    // Source columns may live in an attributes JSONB blob (text accessor) or as physical
    // columns; ResolveColumnExpression returns the right SQL either way. Cast the value to
    // the field's declared SQL type so the encoder emits correctly-typed FlatGeobuf/Geobuf
    // columns (an Integer field becomes int, not text), matching the native path's
    // BuildEncodedBinaryAttributeExpression. The NULLIF(..., '') guard mirrors the native
    // path so empty text from a JSONB accessor does not break a numeric/temporal cast.
    private string BuildEncodedBinaryAttributeExpression(MetadataV2Field field, SqlBuilder sql)
    {
        var column = ResolveColumnExpression(field.Name, sql);
        var nullableText = $"NULLIF(({column})::text, '')";

        return field.Type switch
        {
            MetadataV2FieldType.Integer => $"{nullableText}::integer",
            MetadataV2FieldType.BigInteger => $"{nullableText}::bigint",
            MetadataV2FieldType.Float => $"{nullableText}::real",
            MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => $"{nullableText}::double precision",
            MetadataV2FieldType.Boolean => $"{nullableText}::boolean",
            MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset or MetadataV2FieldType.Date
                => FeatureQueryBuilder.BuildEpochAwareTemporalExpression(column, field.Type),
            MetadataV2FieldType.Time => $"{nullableText}::time",
            MetadataV2FieldType.Uuid => $"{nullableText}::uuid",
            _ => $"({column})::text"
        };
    }
}
