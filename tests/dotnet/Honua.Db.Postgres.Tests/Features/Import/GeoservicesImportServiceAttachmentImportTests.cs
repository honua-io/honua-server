// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.Attachments;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed partial class GeoservicesImportServiceAttachmentImportTests : IAsyncLifetime
{
    // Each test owns a migrated database, so the honua attachment family and its cleanup ledgers hold
    // only that test's rows.
    private readonly PostgresFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializePrivateDatabaseAsync(nameof(GeoservicesImportServiceAttachmentImportTests));

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task ImportLayerAsync_WhenLayerAdvertisesAttachments_CopiesAttachmentsIntoStoreAndReportsCounts()
    {
        const string tableName = "geoservices_attachment_import";
        var schemaName = await _fixture.CreateIsolatedSchemaAsync(nameof(GeoservicesImportServiceAttachmentImportTests));
        var handler = new AttachmentFeatureServerHandler();
        var attachmentStore = new RecordingAttachmentStore();
        var publishingService = new StubLayerPublishingService(publishedLayerId: 42);
        var service = CreateService(handler, attachmentStore, publishingService, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(new GeoservicesImportRequest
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
                ServiceName = "default"
            });

            result.Success.Should().BeTrue();
            result.FeatureCount.Should().Be(2);
            result.PublishedLayerId.Should().Be(42);
            result.AttachmentCount.Should().Be(3);
            result.FailedAttachments.Should().Be(0);

            attachmentStore.Uploaded.Should().HaveCount(3);
            attachmentStore.Uploaded.Select(static a => a.LayerId).Should().AllBeEquivalentTo(42);
            attachmentStore.Uploaded.Select(static a => a.Filename).Should()
                .BeEquivalentTo("photo1.jpg", "photo2.jpg", "notes.txt");

            // Source OBJECTID 1 (Alpha) -> 2 attachments, OBJECTID 2 (Beta) -> 1 attachment.
            var honuaFeatureIds = attachmentStore.Uploaded
                .Select(static a => a.FeatureId)
                .Distinct()
                .OrderBy(static id => id)
                .ToArray();
            honuaFeatureIds.Should().HaveCount(2);
            attachmentStore.Uploaded
                .Where(a => a.FeatureId == honuaFeatureIds[0])
                .Select(static a => a.Filename)
                .OrderBy(static n => n)
                .Should()
                .BeEquivalentTo(["notes.txt", "photo1.jpg"]);
        }
        finally
        {
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WhenAttachmentDownloadFails_CountsFailureAndBlocksSuccess()
    {
        const string tableName = "geoservices_attachment_partial";
        var schemaName = await _fixture.CreateIsolatedSchemaAsync(
            nameof(GeoservicesImportServiceAttachmentImportTests) + "_Failure");
        var handler = new AttachmentFeatureServerHandler(failAttachmentId: 1001);
        var attachmentStore = new RecordingAttachmentStore();
        var publishingService = new StubLayerPublishingService(publishedLayerId: 7);
        var service = CreateService(handler, attachmentStore, publishingService, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(new GeoservicesImportRequest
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
                ServiceName = "default"
            });

            // The copy continued past the failed attachment: the other two still landed.
            result.AttachmentCount.Should().Be(2);
            result.FailedAttachments.Should().Be(1);
            result.Warnings.Should().Contain(static w => w.Contains("failure", StringComparison.OrdinalIgnoreCase));

            // ...but a migration missing one of the source's attachments is not a successful
            // migration. Feature counts match here, which is exactly why attachment parity
            // has to be reconciled on its own evidence.
            result.Success.Should().BeFalse();
            result.NeedsReview.Should().BeTrue();
            result.FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Incomplete);

            var lost = result.FidelityDifferences
                .Should().ContainSingle(d => d.Code == MigrationFidelityDifferenceCodes.AttachmentsLost)
                .Subject;
            lost.Severity.Should().Be(MigrationFidelityDifferenceSeverities.Blocking);
            lost.Subject.Should().Be("attachments");
            lost.Expected.Should().Be("3 attachments in the target store");
            lost.Actual.Should().Be("2 attachments in the target store");
        }
        finally
        {
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WhenImportAttachmentsDisabled_SkipsAttachmentCopy()
    {
        const string tableName = "geoservices_attachment_disabled";
        var schemaName = await _fixture.CreateIsolatedSchemaAsync(
            nameof(GeoservicesImportServiceAttachmentImportTests) + "_Disabled");
        var handler = new AttachmentFeatureServerHandler();
        var attachmentStore = new RecordingAttachmentStore();
        var publishingService = new StubLayerPublishingService(publishedLayerId: 9);
        var service = CreateService(handler, attachmentStore, publishingService, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(new GeoservicesImportRequest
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
            });

            result.Success.Should().BeTrue();
            result.AttachmentCount.Should().Be(0);
            result.FailedAttachments.Should().Be(0);
            attachmentStore.Uploaded.Should().BeEmpty();
            handler.AttachmentRequestPaths.Should().BeEmpty();
        }
        finally
        {
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplaceWithEmptySourceWithoutRecopying_DetachesPriorAttachments()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("AttachmentRemapEmptySource");
        try
        {
            var storage = new ImportStorage();
            var store = CreatePersistentStore(storage);
            var handler = new AttachmentFeatureServerHandler();
            var service = CreateService(handler, store, new StubLayerPublishingService(42), schema);
            (await service.ImportLayerAsync(ReimportRequest(schema))).Success.Should().BeTrue();

            handler.FeatureCount = 0;
            handler.FeaturesJson = """
                {"features":[],"exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
                """;
            var result = await service.ImportLayerAsync(ReimportRequest(schema) with { ImportAttachments = false });

            result.Success.Should().BeTrue();
            result.FeatureCount.Should().Be(0);
            var current = await ReadStoredAsync(schema);
            current.Should().HaveCount(3);
            current.Should().OnlyContain(attachment => attachment.FeatureId < 0);
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplaceFromDifferentSourceWithoutRecopying_DetachesOldSourceAttachments()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("AttachmentRemapDifferentSource");
        try
        {
            var storage = new ImportStorage();
            var store = CreatePersistentStore(storage);
            var handler = new AttachmentFeatureServerHandler();
            var service = CreateService(handler, store, new StubLayerPublishingService(42), schema);
            (await service.ImportLayerAsync(ReimportRequest(schema))).Success.Should().BeTrue();

            handler.HasAttachments = false;
            handler.FeatureCount = 1;
            handler.FeaturesJson = """
                {"features":[{"attributes":{"OBJECTID":2,"Name":"OtherBeta"},"geometry":{"x":-157.2,"y":21.4}}],
                 "exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
                """;
            var differentSourceRequest = ReimportRequest(schema) with
            {
                ServiceUrl = "https://example.com/geoservices/rest/services/OtherInspections/FeatureServer",
                ImportAttachments = false
            };

            var result = await service.ImportLayerAsync(differentSourceRequest);

            result.Success.Should().BeTrue();
            var current = await ReadStoredAsync(schema);
            current.Should().HaveCount(3);
            current.Should().OnlyContain(attachment => attachment.FeatureId < 0);
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
        }
    }

    private GeoservicesImportService CreateService(
        HttpMessageHandler handler,
        IAttachmentStore attachmentStore,
        ILayerPublishingService publishingService,
        string? targetSchema = null)
    {
        var restClient = new GeoServicesRestClient(
            new HttpClient(handler),
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Strict);
        crsRegistry.Setup(registry => registry.ResolveBySridAsync(4326, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<CrsDefinition?>(new CrsDefinition(
                "http://www.opengis.net/def/crs/EPSG/0/4326",
                4326,
                AxisOrder.EastNorth,
                true)));

        return new GeoservicesImportService(
            restClient,
            new FixtureConnectionProvider(_fixture),
            crsRegistry.Object,
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(
                NullLogger<GeoservicesLayerPublicationService>.Instance,
                layerPublishingService: publishingService),
            attachmentStore: attachmentStore,
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(targetSchema));
    }

    private sealed class RecordingAttachmentStore : IAttachmentStore, IImportedAttachmentStore
    {
        public Task<bool> HasLegacyAttachmentsAsync(int layerId, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task<Honua.Core.Features.Attachments.Domain.Attachment> UploadImportedAsync(
            int layerId, long featureId, string source, long sourceParentId, long sourceAttachmentId,
            Guid generation, string filename, string contentType, Stream content, string? keywords,
            CancellationToken cancellationToken)
            => UploadAsync(layerId, featureId, filename, contentType, content, keywords, cancellationToken);

        public Task<bool> CompleteImportAsync(int layerId, Guid generation, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task RemapImportedAttachmentsAsync(
            ImportedAttachmentRemap remap,
            CancellationToken cancellationToken)
            => Task.CompletedTask;

        public List<UploadedAttachment> Uploaded { get; } = [];
        private long _nextId = 1;

        public async Task<Honua.Core.Features.Attachments.Domain.Attachment> UploadAsync(
            int layerId,
            long featureId,
            string filename,
            string contentType,
            Stream content,
            string? keywords = null,
            CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var bytes = buffer.ToArray();
            var id = _nextId++;
            Uploaded.Add(new UploadedAttachment(layerId, featureId, filename, contentType, bytes, keywords));
            return Honua.Core.Features.Attachments.Domain.Attachment.CreateForUpload(
                id,
                featureId,
                layerId,
                filename,
                contentType,
                bytes.LongLength,
                $"test/{layerId}/{featureId}/{Guid.NewGuid():N}",
                keywords);
        }

        public Task<Honua.Core.Features.Attachments.Domain.Attachment?> GetAsync(
            int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
            => Task.FromResult<Honua.Core.Features.Attachments.Domain.Attachment?>(null);

        public Task<Honua.Core.Features.Attachments.Domain.Attachment[]> ListAsync(
            int layerId, long featureId, CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<Honua.Core.Features.Attachments.Domain.Attachment>());

        public Task<Honua.Core.Features.Attachments.Domain.Attachment> CreateAsync(
            int layerId,
            long featureId,
            Honua.Core.Features.Attachments.Domain.Attachment attachment,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Honua.Core.Features.Attachments.Domain.Attachment> UpdateAsync(
            int layerId,
            long featureId,
            Honua.Core.Features.Attachments.Domain.Attachment attachment,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Honua.Core.Features.Attachments.Domain.Attachment> UpdateKeywordsAsync(int layerId, long featureId, long attachmentId, string? keywords, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Honua.Core.Features.Attachments.Domain.Attachment> ReplaceAsync(
            int layerId,
            long featureId,
            long attachmentId,
            string filename,
            string contentType,
            Stream content,
            string? keywords = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(
            int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<Honua.Core.Features.Attachments.Domain.AttachmentContent?> DownloadAsync(
            int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
            => Task.FromResult<Honua.Core.Features.Attachments.Domain.AttachmentContent?>(null);

        public sealed record UploadedAttachment(
            int LayerId,
            long FeatureId,
            string Filename,
            string ContentType,
            byte[] Content,
            string? Keywords);
    }

    private sealed class StubLayerPublishingService(int publishedLayerId) : ILayerPublishingService
    {
        public Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
            string connectionString, string serviceName, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<PublishedLayerSummary> PublishLayerAsync(
            string connectionString,
            LayerPublishRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PublishedLayerSummary
            {
                StorageLayerId = publishedLayerId,
                LayerName = request.LayerName,
                Schema = request.Schema,
                Table = request.Table,
                Description = request.Description,
                GeometryType = request.GeometryType ?? "Point",
                Srid = request.Srid ?? 4326,
                PrimaryKey = request.PrimaryKey,
                FieldCount = 2,
                Enabled = true,
                ServiceName = request.ServiceName ?? "default"
            });

        public Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
            string connectionString,
            int layerId,
            string serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PublishedLayerSummary?>(null);

        public Task<TablePublishValidationResult> ValidateTableForPublishAsync(
            string connectionString,
            TablePublishValidationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TablePublishValidationResult
            {
                IsValid = true,
                Status = "valid",
                Schema = request.Schema,
                Table = request.Table,
                ServiceName = request.ServiceName ?? "default"
            });

        public Task<PublishedLayerSummary?> SetLayerEnabledAsync(
            string connectionString,
            int layerId,
            string? serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PublishedLayerSummary?>(null);

        public Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
            string connectionString,
            string serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
            string connectionString,
            string serviceName,
            CancellationToken cancellationToken = default)
            => Task.FromResult<LayerExtentRefreshResult?>(null);

        public Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
            string connectionString,
            int layerId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<MaterializedFeatureRefreshResult?>(null);

        public Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
            string connectionString,
            string? schema,
            string table,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([]);
    }

    private sealed class AttachmentFeatureServerHandler(long? failAttachmentId = null) : HttpMessageHandler
    {
        public long? FailedDownload { get; set; } = failAttachmentId;
        public bool FailInventory { get; set; }
        public bool HasAttachments { get; set; } = true;
        public string? InventoryJson { get; set; }
        public string? FeaturesJson { get; set; }
        public int FeatureCount { get; set; } = 2;
        public string Payload { get; set; } = "binary-payload";
        public Action? BeforeDownload { get; set; }
        public List<string> AttachmentRequestPaths { get; } = [];

        // Ownership of the HttpResponseMessage instances returned below transfers to the HttpClient
        // pipeline that invokes this handler; they are disposed by the caller, not here
        // (cs/local-not-disposed false positive).
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;

            // Attachment paths
            if (pathAndQuery.Contains("/attachments/", StringComparison.Ordinal))
            {
                AttachmentRequestPaths.Add(pathAndQuery);
                BeforeDownload?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                if (FailedDownload.HasValue && pathAndQuery.EndsWith($"/{FailedDownload.Value}", StringComparison.Ordinal))
                {
                    return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.InternalServerError));
                }

                var resp = new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes(Payload))
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                return Task.FromResult<System.Net.Http.HttpResponseMessage>(resp);
            }

            if (pathAndQuery.Contains("/queryAttachments", StringComparison.Ordinal))
            {
                AttachmentRequestPaths.Add(pathAndQuery);
                if (FailInventory)
                {
                    return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.InternalServerError));
                }

                if (InventoryJson != null)
                {
                    return Task.FromResult(JsonResponse(InventoryJson));
                }

                return Task.FromResult(JsonResponse("""
                    {
                      "attachmentGroups": [
                        {
                          "parentObjectId": 1,
                          "attachmentInfos": [
                            { "id": 1001, "name": "photo1.jpg", "contentType": "image/jpeg", "size": 14 },
                            { "id": 1002, "name": "notes.txt", "contentType": "text/plain", "size": 14 }
                          ]
                        },
                        {
                          "parentObjectId": 2,
                          "attachmentInfos": [
                            { "id": 1003, "name": "photo2.jpg", "contentType": "image/jpeg", "size": 14 }
                          ]
                        }
                      ]
                    }
                    """));
            }

            if (pathAndQuery.EndsWith("/0?f=json", StringComparison.Ordinal) && !HasAttachments)
            {
                return Task.FromResult(JsonResponse("""{"id":0,"name":"Inspections","geometryType":"esriGeometryPoint","maxRecordCount":10,"hasAttachments":false,"fields":[{"name":"OBJECTID","type":"esriFieldTypeOID","nullable":false},{"name":"Name","type":"esriFieldTypeString","nullable":true}]}"""));
            }

            if (pathAndQuery.Contains("returnCountOnly=true", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse($"{{\"count\":{FeatureCount}}}"));
            }

            if (FeaturesJson != null && pathAndQuery.Contains("resultOffset=0&", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(FeaturesJson));
            }

            if (FeaturesJson != null && pathAndQuery.Contains("resultOffset=1&", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""{"features":[],"exceededTransferLimit":false,"spatialReference":{"wkid":4326}}"""));
            }

            return pathAndQuery switch
            {
                "/arcgis/rest/services/Inspections/FeatureServer/0?f=json" => Task.FromResult(JsonResponse("""
                    {
                      "id": 0,
                      "name": "Inspections",
                      "geometryType": "esriGeometryPoint",
                      "maxRecordCount": 10,
                      "hasAttachments": true,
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
                        {
                          "features": [],
                          "exceededTransferLimit": false,
                          "spatialReference": { "wkid": 4326 }
                        }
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
