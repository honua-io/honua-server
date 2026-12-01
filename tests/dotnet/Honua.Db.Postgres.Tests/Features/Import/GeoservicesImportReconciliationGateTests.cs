// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed class GeoservicesImportReconciliationGateTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData("[{\"id\":0,\"relatedTableId\":1,\"keyField\":\"Name\",\"composite\":false}]", 1, false)]
    [InlineData("[{\"id\":0,\"relatedTableId\":1,\"keyField\":\"Name\",\"composite\":true}]", 1, false)]
    [InlineData("[null,{}]", 2, false)]
    [InlineData("[{\"id\":0,\"relatedTableId\":1,\"keyField\":\"Name\",\"composite\":false}]", 0, true)]
    [InlineData("[{\"id\":0,\"relatedTableId\":1,\"keyField\":\"Name\",\"composite\":true}]", 0, true)]
    public async Task ImportLayerAsync_WithUnappliedRelationships_PreservesRowsButRequiresReview(
        string relationshipsJson, int expectedOmissions, bool deferToBatch)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("UnappliedRelationships");
        var reconciliation = new StubReconciliationService(MigrationReconciliationClassifications.Pass, failCount: 0);
        var progress = new RecordingProgress();
        var service = CreateService(new SimpleFeatureServerHandler(relationshipsJson), publishedLayerId: 103, reconciliation, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(BuildRequest("relationship_rows", schemaName) with { DeferRelationshipApplyToBatch = deferToBatch }, progress);

            result.NeedsReview.Should().Be(!deferToBatch);
            result.FidelityVerdict.Should().Be(deferToBatch ? MigrationFidelityVerdicts.Unverified : MigrationFidelityVerdicts.Incomplete);
            var relationshipDifferences = result.FidelityDifferences
                .Where(difference => difference.Code == MigrationFidelityDifferenceCodes.RelationshipOmitted)
                .ToArray();
            relationshipDifferences.Should().HaveCount(expectedOmissions);
            if (expectedOmissions > 0)
            {
                relationshipDifferences.Should().OnlyContain(difference =>
                    difference.Severity == MigrationFidelityDifferenceSeverities.Blocking
                    && difference.Summary.Contains("reviewed relationship manifest", StringComparison.Ordinal));
            }
            progress.Statuses.Should().Contain(deferToBatch ? GeoservicesImportStatus.Completed : GeoservicesImportStatus.NeedsReview);
            progress.Statuses.Should().NotContain(deferToBatch ? GeoservicesImportStatus.NeedsReview : GeoservicesImportStatus.Completed);
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM \"{schemaName}\".relationship_rows";
            (await command.ExecuteScalarAsync()).Should().Be(2L);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WhenReconciliationReportsFail_RoutesToNeedsReviewAndBlocksCompleted()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(GeoservicesImportReconciliationGateTests) + "_fail");
        var reconciliation = new StubReconciliationService(MigrationReconciliationClassifications.Fail, failCount: 1);
        var progress = new RecordingProgress();
        var service = CreateService(new SimpleFeatureServerHandler(), publishedLayerId: 100, reconciliation, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(BuildRequest("recon_gate_fail", schemaName), progress);

            result.Success.Should().BeFalse();
            result.NeedsReview.Should().BeTrue();
            result.ReconciliationArtifact.Should().NotBeNull();
            result.ReconciliationArtifact!.Classification.Should().Be(MigrationReconciliationClassifications.Fail);

            progress.Statuses.Should().Contain(GeoservicesImportStatus.Validating);
            progress.Statuses.Should().Contain(GeoservicesImportStatus.NeedsReview);
            progress.Statuses.Should().NotContain(GeoservicesImportStatus.Completed);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WhenReconciliationPasses_ReachesCompleted()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(GeoservicesImportReconciliationGateTests) + "_pass");
        var reconciliation = new StubReconciliationService(MigrationReconciliationClassifications.Pass, failCount: 0);
        var progress = new RecordingProgress();
        var service = CreateService(new SimpleFeatureServerHandler(), publishedLayerId: 101, reconciliation, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(BuildRequest("recon_gate_pass", schemaName), progress);

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.NeedsReview.Should().BeFalse();
            result.ReconciliationArtifact.Should().NotBeNull();
            result.ReconciliationArtifact!.Classification.Should().Be(MigrationReconciliationClassifications.Pass);

            progress.Statuses.Should().Contain(GeoservicesImportStatus.Validating);
            progress.Statuses.Should().Contain(GeoservicesImportStatus.Completed);
            progress.Statuses.Should().NotContain(GeoservicesImportStatus.NeedsReview);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WithWhereClause_ReconcilesAgainstTheFilteredSourceCount()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(GeoservicesImportReconciliationGateTests) + "_filtered");
        var reconciliation = new CapturingReconciliationService();
        var service = CreateService(new FilteredFeatureServerHandler(), publishedLayerId: 102, reconciliation, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(
                BuildRequest("recon_gate_filtered", schemaName) with { WhereClause = FilteredFeatureServerHandler.Filter });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(2);
            var request = reconciliation.Requests.Should().ContainSingle().Subject;
            var layer = request.Layers.Should().ContainSingle().Subject;
            layer.SourceFeatureCount.Should().Be(2, "the source holds 3 records, of which the filter selects 2");
            layer.FilterMirror.Should().Be(FilteredFeatureServerHandler.Filter);
            layer.TargetContainsOnlyImportedFeatures.Should().BeTrue(
                "the import target holds only the selected rows, so the source filter is provenance, not target SQL");
            result.FidelityDifferences.Should().NotContain(
                d => d.Code == MigrationFidelityDifferenceCodes.SourceChangedDuringTransfer
                    || d.Code == MigrationFidelityDifferenceCodes.SourceSnapshotUnverified);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Theory]
    [InlineData("null", null)]
    [InlineData("{\"wkid\":102100,\"latestWkid\":3857}", "3857")]
    [InlineData("{\"wkid\":3857}", "3857")]
    public async Task ImportLayerAsync_GeometryCensus_UsesStoredTargetIdsAndFilteredExtent(
        string nativeReference, string? expectedExtentSrid)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("GeometryCensus");
        var reconciliation = new CapturingReconciliationService();
        using var source = new GeometryCensusFeatureServerHandler(nativeReference);
        var service = CreateService(source, publishedLayerId: 104, reconciliation, targetSchema: schemaName);
        try
        {
            var result = await service.ImportLayerAsync(
                BuildRequest("geometry_census", schemaName) with { WhereClause = GeometryCensusFeatureServerHandler.Filter });

            result.FeatureCount.Should().Be(4, result.ErrorMessage);
            var layer = reconciliation.Requests.Should().ContainSingle().Subject.Layers.Should().ContainSingle().Subject;
            layer.SourceGeometry.Should().NotBeNull();
            layer.SourceFeatureCount.Should().Be(4);
            layer.TargetContainsOnlyImportedFeatures.Should().BeTrue();
            source.ExtentFilterObserved.Should().BeTrue();
            layer.SourceExtent.Should().Be(BoundingBox.Create(-158, 21, -157, 22, 4326));
            source.ExtentOutputSrid.Should().Be(expectedExtentSrid);
            layer.QueriedSourceExtent.Should().Be(expectedExtentSrid is null
                ? BoundingBox.Create(-157.2, 21.4, -157.2, 21.4, 4326)
                : BoundingBox.Create(-17499504, 2439752, -17499504, 2439752, 3857));

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT objectid, name, geom IS NULL FROM \"{schemaName}\".geometry_census ORDER BY objectid";
            await using var reader = await command.ExecuteReaderAsync();
            var stored = new Dictionary<string, (long Id, bool IsNull)>(StringComparer.Ordinal);
            while (await reader.ReadAsync())
            {
                stored.Add(reader.GetString(1), (reader.GetInt64(0), reader.GetBoolean(2)));
            }

            stored.Should().HaveCount(4);
            stored["explicit-null"].IsNull.Should().BeTrue();
            stored["omitted"].IsNull.Should().BeTrue();
            stored["unconverted"].IsNull.Should().BeTrue();
            stored["present"].IsNull.Should().BeFalse();
            layer.SourceGeometry!.AbsentTargetFeatureIds.Should().BeEquivalentTo(
                new[] { stored["explicit-null"].Id, stored["omitted"].Id });
            layer.SourceGeometry.UnconvertedTargetFeatureIds.Should().BeEquivalentTo(
                new[] { stored["unconverted"].Id });
            layer.SourceGeometry.InvalidTargetFeatureIds.Should().BeEmpty();
            stored.Values.Select(row => row.Id).Should().NotIntersectWith(new long[] { 8536, 10590, 11252, 11323 });
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_InvalidSourcePolygon_StaysDistinctFromNullsAndMetadataCount()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("InvalidSourceGeometry");
        var reconciliation = new CapturingReconciliationService();
        var service = CreateService(
            new InvalidSourceGeometryFeatureServerHandler(),
            publishedLayerId: 105,
            reconciliation,
            targetSchema: schemaName);
        try
        {
            var result = await service.ImportLayerAsync(
                BuildRequest("invalid_source_geometry", schemaName) with
                {
                    WhereClause = InvalidSourceGeometryFeatureServerHandler.Filter
                });

            result.FeatureCount.Should().Be(3, result.ErrorMessage);
            var layer = reconciliation.Requests.Should().ContainSingle().Subject.Layers.Should().ContainSingle().Subject;
            layer.SourceFeatureCount.Should().Be(3);
            layer.TargetContainsOnlyImportedFeatures.Should().BeTrue();
            layer.FilterMirror.Should().Be(InvalidSourceGeometryFeatureServerHandler.Filter);
            layer.FilterFieldMappings.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["Name"] = "name",
                ["Shape"] = "geom"
            });

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT name, objectid, geom IS NULL, ST_IsValid(geom) FROM \"{schemaName}\".invalid_source_geometry ORDER BY objectid";
            await using var reader = await command.ExecuteReaderAsync();
            var stored = new Dictionary<string, (long Id, bool IsNull, bool? Valid)>(StringComparer.Ordinal);
            while (await reader.ReadAsync())
            {
                stored.Add(
                    reader.GetString(0),
                    (reader.GetInt64(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetBoolean(3)));
            }

            stored.Should().HaveCount(3);
            stored["inherited-null"].IsNull.Should().BeTrue();
            stored["invalid-source"].IsNull.Should().BeFalse();
            stored["invalid-source"].Valid.Should().BeTrue();
            stored["valid"].IsNull.Should().BeFalse();
            stored["valid"].Valid.Should().BeTrue();
            layer.SourceGeometry.Should().NotBeNull();
            layer.SourceGeometry!.AbsentTargetFeatureIds.Should().BeEquivalentTo(new[] { stored["inherited-null"].Id });
            layer.SourceGeometry.InvalidTargetFeatureIds.Should().BeEquivalentTo(new[] { stored["invalid-source"].Id });
            layer.SourceGeometry.UnconvertedTargetFeatureIds.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private sealed class InvalidSourceGeometryFeatureServerHandler : HttpMessageHandler
    {
        public const string Filter = "OBJECTID<4";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var filtered = uri.Query.Contains("where=" + Uri.EscapeDataString(Filter), StringComparison.Ordinal);
            string body;
            if (!uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
            {
                body = """
                    {"id":0,"name":"Parcels","geometryType":"esriGeometryPolygon","maxRecordCount":10,
                     "hasAttachments":false,
                     "extent":{"xmin":0,"ymin":0,"xmax":2,"ymax":2,"spatialReference":{"wkid":4326}},
                     "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID","nullable":false},
                               {"name":"Name","type":"esriFieldTypeString","nullable":true},
                               {"name":"Shape","type":"esriFieldTypeGeometry","nullable":true}]}
                    """;
            }
            else if (uri.Query.Contains("returnExtentOnly=true", StringComparison.Ordinal))
            {
                body = """{"extent":{"xmin":0,"ymin":0,"xmax":2,"ymax":2,"spatialReference":{"wkid":4326}}}""";
            }
            else if (uri.Query.Contains("returnCountOnly=true", StringComparison.Ordinal))
            {
                body = filtered ? """{"count":3}""" : """{"count":100}""";
            }
            else if (uri.Query.Contains("resultOffset=0", StringComparison.Ordinal))
            {
                body = """
                    {"features":[
                        {"attributes":{"OBJECTID":1,"Name":"inherited-null"},"geometry":null},
                        {"attributes":{"OBJECTID":2,"Name":"invalid-source"},"geometry":{"rings":[[[0,0],[4,0],[4,3],[1,2],[3,1],[0,3],[0,0]]]}},
                        {"attributes":{"OBJECTID":3,"Name":"valid"},"geometry":{"rings":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]}}
                    ],"exceededTransferLimit":false}
                    """;
            }
            else
            {
                body = """{"features":[],"exceededTransferLimit":false}""";
            }

            // codeql[cs/local-not-disposed]: HttpClient disposes the response after the caller reads it
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class GeometryCensusFeatureServerHandler(string nativeReference) : HttpMessageHandler
    {
        public const string Filter = "OBJECTID > 8000";
        public string? ExtentOutputSrid { get; private set; }
        public bool ExtentFilterObserved { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            string body;
            if (!uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
            {
                body = """
                    {"id":0,"name":"Inspections","geometryType":"esriGeometryPoint","maxRecordCount":10,
                     "hasAttachments":false,"sourceSpatialReference":NATIVE_REFERENCE,
                     "extent":{"xmin":-158,"ymin":21,"xmax":-157,"ymax":22,"spatialReference":{"wkid":4326}},
                     "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID","nullable":false},
                               {"name":"Name","type":"esriFieldTypeString","nullable":true}]}
                    """.Replace("NATIVE_REFERENCE", nativeReference, StringComparison.Ordinal);
            }
            else if (uri.Query.Contains("returnExtentOnly=true", StringComparison.Ordinal))
            {
                ExtentFilterObserved = uri.Query.Contains("where=" + Uri.EscapeDataString(Filter), StringComparison.Ordinal);
                ExtentOutputSrid = System.Web.HttpUtility.ParseQueryString(uri.Query)["outSR"];
                body = ExtentOutputSrid == "3857"
                    ? """{"extent":{"xmin":-17499504,"ymin":2439752,"xmax":-17499504,"ymax":2439752,"spatialReference":{"wkid":3857}}}"""
                    : """{"extent":{"xmin":-157.2,"ymin":21.4,"xmax":-157.2,"ymax":21.4,"spatialReference":{"wkid":4326}}}""";
            }
            else if (uri.Query.Contains("returnCountOnly=true", StringComparison.Ordinal))
            {
                body = """{"count":4}""";
            }
            else if (uri.Query.Contains("resultOffset=0", StringComparison.Ordinal))
            {
                body = """
                    {"features":[
                        {"attributes":{"OBJECTID":8536,"Name":"explicit-null"},"geometry":null},
                        {"attributes":{"OBJECTID":10590,"Name":"omitted"}},
                        {"attributes":{"OBJECTID":11252,"Name":"unconverted"},"geometry":{}},
                        {"attributes":{"OBJECTID":11323,"Name":"present"},"geometry":{"x":-157.2,"y":21.4}}
                    ],"exceededTransferLimit":false}
                    """;
            }
            else
            {
                body = """{"features":[],"exceededTransferLimit":false}""";
            }

            // codeql[cs/local-not-disposed]: HttpClient disposes the response after the caller reads it
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class CapturingReconciliationService : ILayerReconciliationService
    {
        public List<LayerReconciliationRequest> Requests { get; } = [];

        public Task<MigrationReconciliationArtifact> ReconcileAsync(
            LayerReconciliationRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return new StubReconciliationService(MigrationReconciliationClassifications.Pass, failCount: 0)
                .ReconcileAsync(request, cancellationToken);
        }
    }

    private sealed class FilteredFeatureServerHandler : HttpMessageHandler
    {
        public const string Filter = "OBJECTID<3";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            var filtered = pathAndQuery.Contains("where=" + Uri.EscapeDataString(Filter) + "&", StringComparison.Ordinal);

            string body;
            if (pathAndQuery == "/arcgis/rest/services/Inspections/FeatureServer/0?f=json")
            {
                body = """
                    {
                      "id": 0,
                      "name": "Inspections",
                      "geometryType": "esriGeometryPoint",
                      "maxRecordCount": 10,
                      "hasAttachments": false,
                      "extent": { "xmin": -158, "ymin": 21, "xmax": -157, "ymax": 22, "spatialReference": { "wkid": 4326 } },
                      "fields": [
                        { "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false },
                        { "name": "Name", "type": "esriFieldTypeString", "nullable": true }
                      ]
                    }
                    """;
            }
            else if (pathAndQuery.Contains("returnCountOnly=true", StringComparison.Ordinal))
            {
                body = filtered
                    ? """{"count":2}"""
                    : pathAndQuery.Contains("where=1=1&", StringComparison.Ordinal)
                        ? """{"count":3}"""
                        : throw new InvalidOperationException($"Unexpected ArcGIS count request: {pathAndQuery}");
            }
            else if (filtered && pathAndQuery.Contains("resultOffset=0&", StringComparison.Ordinal))
            {
                body = """
                    {
                      "features": [
                        { "attributes": { "OBJECTID": 1, "Name": "Alpha" }, "geometry": { "x": -157.1, "y": 21.3 } },
                        { "attributes": { "OBJECTID": 2, "Name": "Beta" }, "geometry": { "x": -157.2, "y": 21.4 } }
                      ],
                      "exceededTransferLimit": false,
                      "spatialReference": { "wkid": 4326 }
                    }
                    """;
            }
            else if (filtered && pathAndQuery.Contains("resultOffset=", StringComparison.Ordinal))
            {
                body = """{ "features": [], "exceededTransferLimit": false, "spatialReference": { "wkid": 4326 } }""";
            }
            else
            {
                throw new InvalidOperationException($"Unexpected ArcGIS request path: {pathAndQuery}");
            }

            // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that invokes
            // this handler; it is disposed by the caller, not here (cs/local-not-disposed false positive).
            return Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private static GeoservicesImportRequest BuildRequest(string tableName, string schemaName) => new()
    {
        ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
        LayerId = 0,
        TableName = tableName,
        TargetSchema = schemaName,
        TargetSrid = 4326,
        BatchSize = 10,
        RequestTimeoutSeconds = 5,
        MaxRetries = 0,
        AutoPublish = true,
        ServiceName = "default",
        ImportAttachments = false
    };

    private GeoservicesImportService CreateService(
        HttpMessageHandler handler,
        int publishedLayerId,
        ILayerReconciliationService reconciliationService,
        string? targetSchema = null)
    {
        var restClient = new GeoServicesRestClient(
            new HttpClient(handler),
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Loose);

        return new GeoservicesImportService(
            restClient,
            new FixtureConnectionProvider(fixture),
            crsRegistry.Object,
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(
                NullLogger<GeoservicesLayerPublicationService>.Instance,
                layerPublishingService: new StubLayerPublishingService(publishedLayerId),
                reconciliationService: reconciliationService),
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(targetSchema));
    }

    private sealed class StubReconciliationService(string classification, int failCount) : ILayerReconciliationService
    {
        public Task<MigrationReconciliationArtifact> ReconcileAsync(
            LayerReconciliationRequest request,
            CancellationToken cancellationToken = default)
        {
            var artifact = new MigrationReconciliationArtifact
            {
                RunId = request.RunId,
                SourceKind = request.SourceKind,
                Classification = classification,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Summary = new MigrationReconciliationSummary
                {
                    LayerCount = 1,
                    PassCount = failCount == 0 ? 1 : 0,
                    FailCount = failCount
                },
                Layers = [],
                Reasons = failCount > 0 ? ["Injected data loss for gate test."] : [],
                Options = new LayerReconciliationOptions()
            };
            return Task.FromResult(artifact);
        }
    }

    private sealed class RecordingProgress : IProgress<GeoservicesImportProgress>
    {
        public List<GeoservicesImportStatus> Statuses { get; } = [];
        public void Report(GeoservicesImportProgress value) => Statuses.Add(value.Status);
    }

    private sealed class StubLayerPublishingService(int publishedLayerId) : ILayerPublishingService
    {
        public Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
            string connectionString, string serviceName, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<PublishedLayerSummary> PublishLayerAsync(
            string connectionString, LayerPublishRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new PublishedLayerSummary
            {
                StorageLayerId = publishedLayerId,
                LayerName = request.LayerName,
                Schema = request.Schema,
                Table = request.Table,
                GeometryType = request.GeometryType ?? "Point",
                Srid = request.Srid ?? 4326,
                PrimaryKey = request.PrimaryKey,
                FieldCount = 2,
                Enabled = true,
                ServiceName = request.ServiceName ?? "default"
            });

        public Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
            string connectionString, int layerId, string serviceName, bool enabled, CancellationToken cancellationToken = default)
            => Task.FromResult<PublishedLayerSummary?>(null);

        public Task<TablePublishValidationResult> ValidateTableForPublishAsync(
            string connectionString, TablePublishValidationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new TablePublishValidationResult
            {
                IsValid = true,
                Status = "valid",
                Schema = request.Schema,
                Table = request.Table,
                ServiceName = request.ServiceName ?? "default"
            });

        public Task<PublishedLayerSummary?> SetLayerEnabledAsync(
            string connectionString, int layerId, string serviceName, bool enabled, CancellationToken cancellationToken = default)
            => Task.FromResult<PublishedLayerSummary?>(null);

        public Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
            string connectionString, string serviceName, bool enabled, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
            string connectionString, string serviceName, CancellationToken cancellationToken = default)
            => Task.FromResult<LayerExtentRefreshResult?>(null);

        public Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
            string connectionString, int layerId, CancellationToken cancellationToken = default)
            => Task.FromResult<MaterializedFeatureRefreshResult?>(null);

        public Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
            string connectionString, string? schema, string table, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([]);
    }

    private sealed class SimpleFeatureServerHandler(string relationshipsJson = "[]") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            return pathAndQuery switch
            {
                "/arcgis/rest/services/Inspections/FeatureServer/0?f=json" => Task.FromResult(JsonResponse($$"""
                    {
                      "id": 0,
                      "name": "Inspections",
                      "relationships": {{relationshipsJson}},
                      "geometryType": "esriGeometryPoint",
                      "maxRecordCount": 10,
                      "hasAttachments": false,
                      "extent": { "xmin": -158, "ymin": 21, "xmax": -157, "ymax": 22, "spatialReference": { "wkid": 4326 } },
                      "fields": [
                        { "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false },
                        { "name": "Name", "type": "esriFieldTypeString", "nullable": true }
                      ]
                    }
                    """)),
                "/arcgis/rest/services/Inspections/FeatureServer/0/query?where=1%3D1&f=json&returnCountOnly=true" =>
                    Task.FromResult(JsonResponse("""{"count":2}""")),
                "/arcgis/rest/services/Inspections/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=0&resultRecordCount=10&outSR=4326" =>
                    Task.FromResult(JsonResponse("""
                        {
                          "features": [
                            { "attributes": { "OBJECTID": 1, "Name": "Alpha" }, "geometry": { "x": -157.1, "y": 21.3 } },
                            { "attributes": { "OBJECTID": 2, "Name": "Beta" }, "geometry": { "x": -157.2, "y": 21.4 } }
                          ],
                          "exceededTransferLimit": false,
                          "spatialReference": { "wkid": 4326 }
                        }
                        """)),
                "/arcgis/rest/services/Inspections/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=2&resultRecordCount=10&outSR=4326" =>
                    Task.FromResult(JsonResponse("""
                        { "features": [], "exceededTransferLimit": false, "spatialReference": { "wkid": 4326 } }
                        """)),
                _ => throw new InvalidOperationException($"Unexpected ArcGIS request path: {pathAndQuery}")
            };
        }

        private static HttpResponseMessage JsonResponse(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class FixtureConnectionProvider(PostgresFixture postgresFixture) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => postgresFixture.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await postgresFixture.DataSource.OpenConnectionAsync(cancellationToken);

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => operation();
    }
}
