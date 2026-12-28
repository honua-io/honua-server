// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net.Sockets;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Redshift.Features.FeatureStore;
using Honua.Db.Redshift.Features.FeatureStore.Services;
using Npgsql;

namespace Honua.Db.Redshift.Tests;

[Trait("Tier", "Fast")]
public sealed class RedshiftMaskedFieldsAndParityTests
{
    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "category", "secret"];

    private static RedshiftLayerMapping BuildMapping(int? srid = 4326)
        => RedshiftLayerMapping.FromStorage(
            11,
            new LayerStorageMapping(
                TableName: "parcels",
                SchemaName: "public",
                CatalogName: null,
                DatabaseName: null,
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "geom",
                StorageSrid: srid));

    [Fact]
    public void BuildQueries_EnforcedMaskedFields_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ["secret"],
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "objectid",
                OutStatisticFieldName = "total"
            })
        };
        var mapping = BuildMapping();

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("EnforcedMaskedFields", ex.Message, StringComparison.Ordinal);

        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns));
    }

    [Fact]
    public void BuildSelectQuery_EmptyEnforcedMaskedFields_IsAllowed()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ImmutableArray<string>.Empty
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT \"objectid\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildQueries_OutputSridMatchingStorageSrid_SucceedsAcrossAllBuilders()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery
        {
            OutputSrid = 4326,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "objectid",
                OutStatisticFieldName = "total"
            })
        };

        var select = RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);
        var extent = RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns);
        var count = RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns);
        var ids = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns);
        var stats = RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns);

        Assert.Contains("SELECT \"objectid\"", select.Sql, StringComparison.Ordinal);
        Assert.Contains("MIN(ST_XMin(", extent.Sql, StringComparison.Ordinal);
        Assert.Contains("SELECT COUNT(*)", count.Sql, StringComparison.Ordinal);
        Assert.Contains("SELECT \"objectid\"", ids.Sql, StringComparison.Ordinal);
        Assert.Contains("COUNT(\"objectid\")", stats.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildQueries_NonGeometryQueriesWithDifferentOutputSrid_SucceedWhileGeometryQueriesReject()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "objectid",
                OutStatisticFieldName = "total"
            })
        };

        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(BuildMapping(srid: null), query, _attributeColumns));

        var count = RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns);
        var ids = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns);
        var stats = RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns);

        Assert.Contains("SELECT COUNT(*)", count.Sql, StringComparison.Ordinal);
        Assert.Contains("SELECT \"objectid\"", ids.Sql, StringComparison.Ordinal);
        Assert.Contains("COUNT(\"objectid\")", stats.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void TrimProbeResult_LimitZeroWithProbedRow_ReturnsEmptyAndSignalsHasMore()
    {
        var probedRow = Feature.Create(1L, null, ImmutableDictionary<string, object?>.Empty);

        var (trimmed, hasMore) = RedshiftFeatureStore.TrimProbeResult(0, [probedRow]);
        var (emptyTrimmed, emptyHasMore) = RedshiftFeatureStore.TrimProbeResult(0, ImmutableArray<Feature>.Empty);

        Assert.Empty(trimmed);
        Assert.True(hasMore);
        Assert.Empty(emptyTrimmed);
        Assert.False(emptyHasMore);
    }

    [Fact]
    public void WrapException_ClassifiesTimeoutsAsTimeoutExceptionAndOtherErrorsAsInvalidOperation()
    {
        var direct = RedshiftFeatureDataAccess.WrapException(11, "select", new TimeoutException("timed out"));
        var wrappedTimeout = RedshiftFeatureDataAccess.WrapException(
            11,
            "select",
            new NpgsqlException("read timeout", new TimeoutException("inner timeout")));
        var wrappedSocket = RedshiftFeatureDataAccess.WrapException(
            11,
            "select",
            new NpgsqlException("socket timeout", new SocketException((int)SocketError.TimedOut)));
        var queryCanceled = RedshiftFeatureDataAccess.WrapException(
            11,
            "count",
            new PostgresException("statement timeout", "ERROR", "ERROR", "57014"));
        var syntaxError = RedshiftFeatureDataAccess.WrapException(
            11,
            "select",
            new PostgresException("syntax error", "ERROR", "ERROR", "42601"));

        Assert.IsType<TimeoutException>(direct);
        Assert.IsType<TimeoutException>(wrappedTimeout);
        Assert.IsType<TimeoutException>(wrappedSocket);
        Assert.IsType<TimeoutException>(queryCanceled);
        Assert.IsType<InvalidOperationException>(syntaxError);
    }
}
