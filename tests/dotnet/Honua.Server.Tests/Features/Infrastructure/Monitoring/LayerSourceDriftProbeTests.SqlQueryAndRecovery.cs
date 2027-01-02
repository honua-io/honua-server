// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class LayerSourceDriftProbeTests
{
    [UnitTest]
    public async Task ScanAsync_SqlQueryDroppedSourceTable_ReportsSourceMissingWithoutTableName()
    {
        var layer = new LayerSource(1)
        {
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = "SELECT id, owner_name FROM parcels" },
            ExtraFields = [new() { Name = "owner_name", Type = MetadataV2FieldType.String }],
        };
        var sawSchemaOnly = false;
        var probe = CreateProbe(
            [layer],
            new ProbeOverrides
            {
                SqlQueryIntrospector = (_, request, _) =>
                {
                    sawSchemaOnly = request.SchemaOnly;
                    var pgEx = new PostgresException("relation \"parcels\" does not exist", "ERROR", "ERROR", "42P01");
                    return Task.FromException<SqlQueryIntrospectionResult>(
                        new LayerPublishingException(LayerPublishingErrorKind.Validation, pgEx.MessageText, pgEx));
                },
            });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.True(sawSchemaOnly);
        var drifted = Assert.Single(scan.DriftedLayers);
        Assert.Equal(1, drifted.StorageLayerId);
        Assert.True(drifted.SourceMissing);
        Assert.Null(drifted.QualifiedTableName);
    }

    [UnitTest]
    public Task ScanAsync_SqlQueryStatementTimeout_MarksLayerInconclusiveAndLogsCause()
        => ScanTimedOutSqlQueryAndExpectLoggedCauseAsync(connectionId: null);

    [IntegrationTest]
    public async Task ScanAsync_SqlQueryStatementTimeoutOnExternalConnection_LogsCauseWithConnectionId()
    {
        var database = new DatabaseFixtureAdapter();
        await database.InitializeAsync();
        try
        {
            var connectionId = Guid.NewGuid();
            _connections.ResolveConnectionStringAsync(connectionId, Arg.Any<CancellationToken>()).Returns(database.ConnectionString);

            await ScanTimedOutSqlQueryAndExpectLoggedCauseAsync(connectionId);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private async Task ScanTimedOutSqlQueryAndExpectLoggedCauseAsync(Guid? connectionId)
    {
        var logger = new MockLogger<LayerValidationService>();
        var failure = new LayerPublishingException(
            LayerPublishingErrorKind.Validation,
            "canceling statement due to statement timeout",
            new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", "57014"));
        var layer = new LayerSource(42, connectionId)
        {
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = "SELECT id FROM parcels" },
        };
        var probe = CreateProbe(
            [layer],
            new ProbeOverrides
            {
                SqlQueryIntrospector = (_, _, _) => Task.FromException<SqlQueryIntrospectionResult>(failure),
                ValidationLogger = logger,
            });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Empty(scan.DriftedLayers);
        Assert.Equal([42], scan.UncheckedLayerIds);
        Assert.Equal(1, scan.FailedLayerChecks);
        var warning = Assert.Single(logger.LogCalls, call => call.LogLevel == LogLevel.Warning);
        Assert.Same(failure, warning.Exception);
        Assert.Contains("42", warning.Message, StringComparison.Ordinal);
        Assert.Contains(connectionId?.ToString("D") ?? string.Empty, warning.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ScanAsync_SqlQueryColumnRenamedOrRetyped_ReportsDriftedColumnsWithoutTableName()
    {
        var layer = new LayerSource(1)
        {
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = "SELECT id, owner_name, population FROM parcels" },
            ExtraFields =
            [
                new() { Name = "owner_name", Type = MetadataV2FieldType.String },
                new() { Name = "population", Type = MetadataV2FieldType.Integer },
            ],
        };
        var idColumn = new ColumnInfo { Name = "id", DataType = "integer", IsPrimaryKey = true };
        var probe = CreateProbe(
            [layer],
            new ProbeOverrides
            {
                SqlQueryIntrospector = (_, _, _) => Task.FromResult(new SqlQueryIntrospectionResult
                {
                    PrimaryKeyColumn = idColumn,
                    Columns =
                    [
                        idColumn,
                        new() { Name = "Owner_Name", DataType = "text" },
                        new() { Name = "population", DataType = "text" },
                    ],
                }),
            });

        var scan = await probe.ScanAsync(CancellationToken.None);

        var drifted = Assert.Single(scan.DriftedLayers);
        Assert.False(drifted.SourceMissing);
        Assert.Null(drifted.QualifiedTableName);
        Assert.Equal(["owner_name", "population"], drifted.ChangedColumns);
    }

    [UnitTest]
    public async Task ScanAsync_SqlQueryHealthy_ReportsNoDrift()
    {
        var layer = new LayerSource(1)
        {
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = "SELECT id, owner_name FROM parcels" },
            ExtraFields = [new() { Name = "owner_name", Type = MetadataV2FieldType.String }],
        };
        var idColumn = new ColumnInfo { Name = "id", DataType = "integer", IsPrimaryKey = true };
        var probe = CreateProbe(
            [layer],
            new ProbeOverrides
            {
                SqlQueryIntrospector = (_, _, _) => Task.FromResult(new SqlQueryIntrospectionResult
                {
                    PrimaryKeyColumn = idColumn,
                    Columns = [idColumn, new() { Name = "owner_name", DataType = "text" }],
                }),
            });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Empty(scan.DriftedLayers);
        Assert.Empty(scan.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_DocumentAttributesLayerWithMatchingPhysicalColumn_DoesNotReportTypeDrift()
    {
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(new TableInfo
            {
                Schema = "public",
                Table = "layer_1",
                Columns =
                [
                    new() { Name = "id", DataType = "integer", IsPrimaryKey = true },
                    new() { Name = "attributes", DataType = "jsonb" },
                    new() { Name = "created_at", DataType = "timestamp with time zone" },
                ],
            });
        var layer = new LayerSource(1)
        {
            AttributesColumn = "attributes",
            ExtraFields = [new() { Name = "created_at", Type = MetadataV2FieldType.String }],
        };

        var scan = await CreateProbe([layer]).ScanAsync(CancellationToken.None);

        Assert.Empty(scan.DriftedLayers);
        Assert.Empty(scan.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_ComputedExpressionField_IsSkippedByPhysicalColumnValidation()
    {
        _discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(new TableInfo
            {
                Schema = "public",
                Table = "layer_1",
                Columns =
                [
                    new() { Name = "id", DataType = "integer", IsPrimaryKey = true },
                    new() { Name = "area", DataType = "text" },
                ],
            });
        var layer = new LayerSource(1)
        {
            ExtraFields =
            [
                new() { Name = "area", Type = MetadataV2FieldType.Double, Expression = "ST_Area(geom)" },
                new() { Name = "label", Type = MetadataV2FieldType.String, Expression = "'parcel'" },
            ],
        };

        var scan = await CreateProbe([layer]).ScanAsync(CancellationToken.None);

        Assert.Empty(scan.DriftedLayers);
        Assert.Empty(scan.UncheckedLayerIds);
    }

    [UnitTest]
    public async Task ScanAsync_RecordedSourceChangeRestoredBeforeCleanSweep_ClearsDriftedLayer()
    {
        var changeLog = new InMemoryLayerSourceChangeLog();
        await changeLog.RecordAsync(
            new LayerSourceChange(1, ["owner_name"]) { DetectedAt = _clock.Now },
            CancellationToken.None);
        var probe = CreateProbe([new(1)], new ProbeOverrides { ChangeLog = changeLog });

        var whileDetected = await probe.ScanAsync(CancellationToken.None);
        Assert.Equal(1, Assert.Single(whileDetected.DriftedLayers).StorageLayerId);

        _clock.Now = _clock.Now.AddMinutes(1);
        var afterRestore = await probe.ScanAsync(CancellationToken.None);

        Assert.Empty(afterRestore.DriftedLayers);
    }

    [UnitTest]
    public async Task ScanAsync_ChangeLogReadFails_PreservesSweepDriftAndMarksPartial()
    {
        _layersWithoutTable.Add(1);
        var logger = new MockLogger<LayerValidationSourceDriftProbe>();
        var failure = new InvalidOperationException("change log down");
        var failingLog = Substitute.For<ILayerSourceChangeLog>();
        failingLog.ListAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<LayerSourceChange>>(failure));
        var probe = CreateProbe([new(1)], new ProbeOverrides { ChangeLog = failingLog, Logger = logger });

        var scan = await probe.ScanAsync(CancellationToken.None);

        Assert.Equal(1, Assert.Single(scan.DriftedLayers).StorageLayerId);
        Assert.Equal(1, scan.FailedLayerChecks);
        Assert.Same(failure, Assert.Single(logger.LogCalls, call => call.LogLevel == LogLevel.Warning).Exception);
    }
}
