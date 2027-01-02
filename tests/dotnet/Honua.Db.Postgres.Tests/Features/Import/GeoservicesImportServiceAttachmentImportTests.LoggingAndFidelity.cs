// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportServiceAttachmentImportTests
{
    [Theory]
    [InlineData("legacy", 78219)]
    [InlineData("reconcile", 78220)]
    public async Task ImportLayerAsync_WhenLocalAttachmentStoreFails_LogsLocalEventsInsteadOfRemoteBatchEvent(
        string phase,
        int expectedEventId)
    {
        var schemaName = await _fixture.CreateIsolatedSchemaAsync($"AttachmentLocalLog_{phase}");
        var logger = CreateEnabledImportLogger();
        _serviceLogger = logger;
        var store = new RecordingAttachmentStore
        {
            FailLegacyCheck = phase == "legacy",
            FailCompleteImport = phase == "reconcile"
        };
        var service = CreateService(CreateAttachmentEnabledHandler(), store, new StubLayerPublishingService(42), targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(CreateAutoPublishRequest(schemaName, $"local_att_{phase}"));

            result.NeedsReview.Should().BeTrue();
            var logs = ReadImportLogCalls(logger);
            logs.Should().NotContain(args => ((EventId)args[1]!).Id == 7838);
            logs.Should().Contain(args =>
                (LogLevel)args[0]! == LogLevel.Warning
                && args[3] is Exception
                && ((EventId)args[1]!).Id == expectedEventId);
        }
        finally
        {
            _serviceLogger = NullLogger<GeoservicesImportService>.Instance;
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ZEnabledLayer_DoesNotLogHigherDimensionDropWarning()
    {
        var schemaName = await _fixture.CreateIsolatedSchemaAsync("ImportHasZTrue");
        var logger = CreateEnabledImportLogger();
        _serviceLogger = logger;
        var handler = CreateElevationHandler("true");
        var service = CreateService(handler, new RecordingAttachmentStore(), new StubLayerPublishingService(42), targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(CreateTableOnlyRequest(schemaName, "elevations_z"));

            result.Success.Should().BeTrue();
            ReadImportLogCalls(logger).Should().NotContain(args => ((EventId)args[1]!).Id == 7831);
        }
        finally
        {
            _serviceLogger = NullLogger<GeoservicesImportService>.Instance;
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_2DLayerWithZCoordinates_LogsHigherDimensionDropWarning()
    {
        var schemaName = await _fixture.CreateIsolatedSchemaAsync("ImportHasZFalse");
        var logger = CreateEnabledImportLogger();
        _serviceLogger = logger;
        var handler = CreateElevationHandler("false");
        var service = CreateService(handler, new RecordingAttachmentStore(), new StubLayerPublishingService(42), targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(CreateTableOnlyRequest(schemaName, "elevations_2d"));

            result.Success.Should().BeTrue();
            ReadImportLogCalls(logger).Should().Contain(args => ((EventId)args[1]!).Id == 7831);
        }
        finally
        {
            _serviceLogger = NullLogger<GeoservicesImportService>.Instance;
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WhenRowInsertsFail_LogsObjectIdTableExceptionAndListsObjectIdsInWarning()
    {
        var schemaName = await _fixture.CreateIsolatedSchemaAsync("RowFailureDetails");
        var logger = CreateEnabledImportLogger();
        _serviceLogger = logger;
        var service = CreateService(CreateShortCodeHandler(), new RecordingAttachmentStore(), new StubLayerPublishingService(42), targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(CreateTableOnlyRequest(schemaName, "short_names_tbl"));

            result.FeatureCount.Should().Be(1);
            result.FailedFeatures.Should().Be(6);
            result.Warnings.Should().Contain(w =>
                w.Contains("failed to insert", StringComparison.Ordinal)
                && w.Contains("101, 102, 103, 104, 105, ...", StringComparison.Ordinal)
                && !w.Contains("106", StringComparison.Ordinal));

            var rowLogs = ReadImportLogCalls(logger).Where(args => ((EventId)args[1]!).Id == 7828).ToArray();
            rowLogs.Should().HaveCount(6);
            rowLogs.Should().OnlyContain(args => args[3] is Exception && args[2]!.ToString()!.Contains("short_names_tbl", StringComparison.Ordinal));
            rowLogs.Should().Contain(args => args[2]!.ToString()!.Contains("101", StringComparison.Ordinal));
            rowLogs.Should().Contain(args => args[2]!.ToString()!.Contains("106", StringComparison.Ordinal));
        }
        finally
        {
            _serviceLogger = NullLogger<GeoservicesImportService>.Instance;
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_EmptyPointGeometries_DoNotTriggerGeometryUnconvertedBlockingDifference()
    {
        var schemaName = await _fixture.CreateIsolatedSchemaAsync("EmptyPointFidelity");
        var logger = CreateEnabledImportLogger();
        _serviceLogger = logger;
        var service = CreateService(CreateEmptyPointHandler(), new RecordingAttachmentStore(), new StubLayerPublishingService(42), targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(CreateTableOnlyRequest(schemaName, "empty_points_tbl"));

            result.Success.Should().BeTrue();
            result.NeedsReview.Should().BeFalse();
            result.FeatureCount.Should().Be(6);
            result.FidelityDifferences.Should().NotContain(d => d.Code == MigrationFidelityDifferenceCodes.GeometryUnconverted);
            ReadImportLogCalls(logger).Should().NotContain(args => ((EventId)args[1]!).Id == 7830);
        }
        finally
        {
            _serviceLogger = NullLogger<GeoservicesImportService>.Instance;
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    private static ILogger<GeoservicesImportService> CreateEnabledImportLogger()
    {
        var logger = Substitute.For<ILogger<GeoservicesImportService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static object?[][] ReadImportLogCalls(ILogger<GeoservicesImportService> logger) =>
        logger.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(static call => call.GetArguments())
            .ToArray();

    private static GeoservicesImportRequest CreateAutoPublishRequest(string schemaName, string tableName) => new()
    {
        ServiceUrl = "https://example.com/geoservices/rest/services/Inspections/FeatureServer",
        LayerId = 0,
        TableName = tableName,
        TargetSchema = schemaName,
        TargetSrid = 4326,
        BatchSize = 10,
        RequestTimeoutSeconds = 5,
        MaxRetries = 0,
        AutoPublish = true,
        ServiceName = "default"
    };

    private static GeoservicesImportRequest CreateTableOnlyRequest(string schemaName, string tableName) =>
        CreateAutoPublishRequest(schemaName, tableName) with { AutoPublish = false, ImportAttachments = false };

    private static AttachmentFeatureServerHandler CreateAttachmentEnabledHandler() => new()
    {
        HasAttachments = true,
        FeatureCount = 1,
        LayerInfoJson = """
            {"id":0,"name":"Inspections","geometryType":"esriGeometryPoint","maxRecordCount":10,"hasAttachments":true,
             "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID","nullable":false},
                       {"name":"Name","type":"esriFieldTypeString","nullable":true}]}
            """,
        FeaturesJson = """
            {"features":[{"attributes":{"OBJECTID":1,"Name":"Alpha"},"geometry":{"x":-157.1,"y":21.3}}],
             "exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
            """,
        InventoryJson = """
            {"attachmentGroups":[{"parentObjectId":1,
             "attachmentInfos":[{"id":1001,"name":"photo1.jpg","contentType":"image/jpeg","size":14}]}]}
            """
    };

    private static AttachmentFeatureServerHandler CreateElevationHandler(string hasZJson) => new()
    {
        HasAttachments = false,
        FeatureCount = 1,
        LayerInfoJson = $$"""
            {"id":0,"name":"Elevations","geometryType":"esriGeometryPoint","hasZ":{{hasZJson}},
             "maxRecordCount":10,"hasAttachments":false,
             "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID","nullable":false},
                       {"name":"Name","type":"esriFieldTypeString","nullable":true}]}
            """,
        FeaturesJson = """
            {"features":[{"attributes":{"OBJECTID":1,"Name":"Peak"},"geometry":{"x":-157.1,"y":21.3,"z":12.5}}],
             "exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
            """
    };

    private static AttachmentFeatureServerHandler CreateShortCodeHandler() => new()
    {
        HasAttachments = false,
        FeatureCount = 7,
        LayerInfoJson = """
            {"id":0,"name":"ShortNames","geometryType":"esriGeometryPoint","maxRecordCount":10,"hasAttachments":false,
             "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID","nullable":false},
                       {"name":"Code","type":"esriFieldTypeString","length":4,"nullable":true}]}
            """,
        FeaturesJson = """
            {"features":[
              {"attributes":{"OBJECTID":101,"Code":"too-long-1"},"geometry":{"x":-157.1,"y":21.3}},
              {"attributes":{"OBJECTID":102,"Code":"too-long-2"},"geometry":{"x":-157.2,"y":21.4}},
              {"attributes":{"OBJECTID":103,"Code":"too-long-3"},"geometry":{"x":-157.3,"y":21.5}},
              {"attributes":{"OBJECTID":104,"Code":"too-long-4"},"geometry":{"x":-157.4,"y":21.6}},
              {"attributes":{"OBJECTID":105,"Code":"too-long-5"},"geometry":{"x":-157.5,"y":21.7}},
              {"attributes":{"OBJECTID":106,"Code":"too-long-6"},"geometry":{"x":-157.6,"y":21.8}},
              {"attributes":{"OBJECTID":107,"Code":"ok"},"geometry":{"x":-157.7,"y":21.9}}
            ],"exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
            """
    };

    private static AttachmentFeatureServerHandler CreateEmptyPointHandler() => new()
    {
        HasAttachments = false,
        FeatureCount = 6,
        FeaturesJson = """
            {"features":[
              {"attributes":{"OBJECTID":1,"Name":"Valid"},"geometry":{"x":-157.1,"y":21.3}},
              {"attributes":{"OBJECTID":2,"Name":"NaNPoint"},"geometry":{"x":"NaN","y":"NaN"}},
              {"attributes":{"OBJECTID":3,"Name":"NullPoint"},"geometry":{"x":null,"y":null}},
              {"attributes":{"OBJECTID":4,"Name":"NullXOnly"},"geometry":{"x":null}},
              {"attributes":{"OBJECTID":5,"Name":"NaNXOnly"},"geometry":{"x":"NaN"}},
              {"attributes":{"OBJECTID":6,"Name":"HalfEmpty"},"geometry":{"x":"NaN","y":21.3}}
            ],"exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
            """
    };
}
