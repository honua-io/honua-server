// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesLayerPublicationServiceTests
{
    [Fact]
    public async Task TryPublishImportedLayerAsync_PrefersSourceLayerIdAsServiceLayerIndex()
    {
        LayerPublishRequest? captured = null;
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync("Host=unused", It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .Callback<string, LayerPublishRequest, CancellationToken>((_, req, _) => captured = req)
            .ReturnsAsync(new PublishedLayerSummary
            {
                StorageLayerId = 42,
                ServiceLayerIndex = 3,
                LayerName = "Parcels",
                Schema = "honua_data",
                Table = "parcels",
                GeometryType = "Polygon",
                Srid = 4326,
                ServiceName = "planning",
                Enabled = true,
            });
        var publication = new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();

        var result = await publication.TryPublishImportedLayerAsync(new()
        {
            ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
            LayerId = 3,
            TableName = "parcels",
            ServiceName = "planning",
        }, "honua_data", new() { Id = 3, Name = "Parcels", Fields = [] }, warnings, null, "job", DateTimeOffset.UtcNow,
            1, "Host=unused", CancellationToken.None);

        result.Should().NotBeNull();
        captured.Should().NotBeNull();
        captured!.PreferredServiceLayerIndex.Should().Be(3);
        captured.ServiceLayerIndex.Should().BeNull("a taken source layer id must not fail the import");
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task TryPublishImportedLayerAsync_RemapsSourceEditFieldsInfoOntoPublishRequest()
    {
        LayerPublishRequest? captured = null;
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync("Host=unused", It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .Callback<string, LayerPublishRequest, CancellationToken>((_, req, _) => captured = req)
            .ReturnsAsync(PublishedParcels());
        var publication = new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);

        await publication.TryPublishImportedLayerAsync(new()
        {
            ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
            LayerId = 0,
            TableName = "parcels",
            ServiceName = "planning",
        }, "honua_data", CreateTrackedParcelsLayerInfo(), [], null, "job", DateTimeOffset.UtcNow, 1, "Host=unused", CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.EditorTracking.Should().BeEquivalentTo(new LayerEditorTracking
        {
            CreatorField = "created_user",
            CreatedAtField = "created_date",
            EditorField = "last_edited_user",
            UpdatedAtField = "last_edited_date"
        });
    }

    private static GeoservicesLayerInfo CreateTrackedParcelsLayerInfo() => new()
    {
        Id = 0,
        Name = "Parcels",
        GeometryType = "esriGeometryPolygon",
        Fields =
        [
            new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeOID" },
            new GeoservicesFieldInfo { Name = "Created User", Type = "esriFieldTypeString" },
            new GeoservicesFieldInfo { Name = "Created Date", Type = "esriFieldTypeDate" },
            new GeoservicesFieldInfo { Name = "Last Edited User", Type = "esriFieldTypeString" },
            new GeoservicesFieldInfo { Name = "Last Edited Date", Type = "esriFieldTypeDate" }
        ],
        EditFieldsInfo = new GeoservicesEditFieldsInfo
        {
            CreatorField = "Created User",
            CreationDateField = "Created Date",
            EditorField = "Last Edited User",
            EditDateField = "Last Edited Date"
        }
    };

    [Fact]
    public void ResolveEditorTracking_WhenNamedTrackingFieldIsMissing_ReportsMissingField()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 0,
            Name = "Parcels",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = "created_user", Type = "esriFieldTypeString" }
            ],
            EditFieldsInfo = new GeoservicesEditFieldsInfo
            {
                CreatorField = "created_user",
                EditorField = "missing_editor_col"
            }
        };

        var resolution = GeoservicesImportColumns.ResolveEditorTracking(layerInfo, GeoservicesImportColumns.Map(layerInfo));

        resolution.Tracking.Should().BeEquivalentTo(new LayerEditorTracking { CreatorField = "created_user" });
        resolution.MissingFields.Should().ContainSingle().Which.Should().Contain("missing_editor_col");
    }

    [Theory]
    [InlineData(false, LayerPublishingErrorKind.Conflict)]
    [InlineData(false, LayerPublishingErrorKind.Validation)]
    [InlineData(false, LayerPublishingErrorKind.NotFound)]
    [InlineData(true, LayerPublishingErrorKind.Conflict)]
    [InlineData(true, LayerPublishingErrorKind.Validation)]
    [InlineData(true, LayerPublishingErrorKind.NotFound)]
    [InlineData(false, LayerPublishingErrorKind.Unknown)]
    [InlineData(true, LayerPublishingErrorKind.Unknown)]
    public async Task TryPublishImportedLayerAsync_PlannedTargetRefused_PreservesMappingReason(bool replacing, LayerPublishingErrorKind errorKind)
    {
        const string reason = "The planned import folder changed. Select a new target mapping.";
        var refusal = new LayerPublishingException(errorKind, reason);
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync("Host=unused", It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .ThrowsAsync(replacing ? new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27) : refusal);
        if (replacing)
            publishing.Setup(service => service.RewritePublishedLayerFieldsAsync("Host=unused", 27, It.IsAny<LayerPublishRequest>(), CancellationToken.None))
                .ThrowsAsync(refusal);
        var publication = new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();

        var result = await publication.TryPublishImportedLayerAsync(new()
        {
            ServiceUrl = "https://example.com/rest/services/Survey/Parcels/FeatureServer",
            LayerId = 0,
            TableName = "parcels",
            ServiceName = "planned",
            Target = new() { ServiceId = "planned-id", ServiceName = "planned", PublicName = "Parcels" }
        }, "honua_data", new() { Id = 0, Name = "Parcels", Fields = [] }, warnings, null, "job", DateTimeOffset.UtcNow,
            1, "Host=unused", CancellationToken.None, replacingExistingTarget: replacing);

        result.Should().BeNull();
        var warning = warnings.Should().ContainSingle().Which;
        if (errorKind == LayerPublishingErrorKind.Unknown) warning.Should().NotContain(reason);
        else warning.Should().Be(reason);
        publishing.Verify(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TryPublishImportedLayerAsync_PlannedReplacementReturnsAnotherService_RefusesWithoutRefreshing()
    {
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync("Host=unused", It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .ThrowsAsync(new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27));
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync("Host=unused", 27, It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .ReturnsAsync(PublishedParcels());
        var publication = new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();
        var result = await publication.TryPublishImportedLayerAsync(new()
        {
            ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
            LayerId = 0,
            TableName = "parcels",
            ServiceName = "different",
            Target = new() { ServiceId = "different-id", ServiceName = "different", PublicName = "Parcels" }
        }, "honua_data", new() { Id = 0, Name = "Parcels", Fields = [] }, warnings, null, "job", DateTimeOffset.UtcNow,
            1, "Host=unused", CancellationToken.None, replacingExistingTarget: true);
        result.Should().BeNull();
        warnings.Should().ContainSingle().Which.Should().Contain("planned import service");
        publishing.Verify(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task TryPublishImportedLayerAsync_ConflictRecoveryFails_WarnsUnlessCancelled(
        bool failListing, int failureKind)
    {
        Exception failure = failureKind switch
        {
            1 => new LayerPublishingException(LayerPublishingErrorKind.Validation, "Recovery failed."),
            2 => new OperationCanceledException(),
            _ => new InvalidOperationException("Recovery failed.")
        };
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync(
                "Host=unused", It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .ThrowsAsync(new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27));
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync(
                "Host=unused", 27, It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .Returns(Task.FromResult<PublishedLayerSummary?>(null));
        var refresh = publishing.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
            "Host=unused", "honua_data", "parcels", CancellationToken.None));
        if (failListing)
        {
            refresh.ReturnsAsync([]);
            publishing.Setup(service => service.ListPublishedLayersAsync(
                    "Host=unused", "planning", CancellationToken.None))
                .ThrowsAsync(failure);
        }
        else
        {
            refresh.ThrowsAsync(failure);
        }

        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();
        var act = () => sut.TryPublishImportedLayerAsync(
            new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
                LayerId = 0,
                TableName = "parcels",
                ServiceName = "planning",
                AutoPublish = true,
                OverwriteExisting = true
            },
            "honua_data",
            new GeoservicesLayerInfo { Id = 0, Name = "Parcels", Fields = [] },
            warnings, null, "job-1", DateTimeOffset.UtcNow, 2,
            "Host=unused", CancellationToken.None, replacingExistingTarget: true);

        if (failureKind == 2)
        {
            (await act.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(failure);
            warnings.Should().BeEmpty();
        }
        else
        {
            (await act()).Should().BeNull();
            warnings.Should().ContainSingle().Which.Should().Be(
                "AutoPublish was requested, but publishing did not complete.");
        }

        publishing.VerifyAll();
        if (!failListing)
        {
            publishing.Verify(service => service.ListPublishedLayersAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task SRV_IMP_002_ReimportingPublishedLayer_RefreshesAndReusesExistingPublication()
    {
        const string connectionString = "Host=unused";
        var existing = new PublishedLayerSummary
        {
            StorageLayerId = 27,
            LayerName = "Parcels",
            Schema = "honua_data",
            Table = "parcels",
            GeometryType = "MULTIPOLYGON",
            Srid = 4326,
            ServiceName = "planning",
            Enabled = true
        };
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync(
                connectionString,
                It.IsAny<LayerPublishRequest>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                "Layer already exists.",
                existing.StorageLayerId));
        publishing.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
                connectionString,
                existing.Schema,
                existing.Table,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MaterializedFeatureRefreshResult
            {
                StorageLayerId = existing.StorageLayerId,
                LayerName = existing.LayerName,
                Schema = existing.Schema,
                Table = existing.Table,
                MaterializedFeatureCount = 2
            }]);
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync(
                connectionString,
                existing.StorageLayerId,
                It.IsAny<LayerPublishRequest>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<PublishedLayerSummary?>(null));
        publishing.Setup(service => service.ListPublishedLayersAsync(
                connectionString,
                existing.ServiceName,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([existing]);

        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance,
            publishing.Object);
        var warnings = new List<string>();

        var result = await sut.TryPublishImportedLayerAsync(
            new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
                LayerId = 0,
                TableName = existing.Table,
                TargetSchema = existing.Schema,
                TargetSrid = existing.Srid,
                AutoPublish = true,
                ServiceName = existing.ServiceName,
                OverwriteExisting = true
            },
            existing.Schema,
            new GeoservicesLayerInfo
            {
                Id = 0,
                Name = existing.LayerName,
                GeometryType = "esriGeometryPolygon",
                Fields = []
            },
            warnings,
            progress: null,
            jobId: "job-1",
            startedAt: DateTimeOffset.UtcNow,
            featuresProcessed: 2,
            connectionString,
            CancellationToken.None,
            replacingExistingTarget: true);

        result.Should().BeSameAs(existing);
        warnings.Should().NotContain(warning => warning.Contains("publishing did not complete", StringComparison.Ordinal));
        publishing.VerifyAll();
    }

    [Fact]
    public async Task ReimportConflict_RewritesFieldMetadataBeforeRefreshingTheSnapshot()
    {
        const string connectionString = "Host=unused";
        var rewritten = new PublishedLayerSummary
        {
            StorageLayerId = 27,
            LayerName = "Parcels",
            Schema = "honua_data",
            Table = "parcels",
            GeometryType = "MULTIPOLYGON",
            Srid = 4326,
            ServiceName = "planning",
            FieldCount = 4,
            Enabled = true
        };
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync(
                connectionString, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", rewritten.StorageLayerId));
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync(
                connectionString, rewritten.StorageLayerId, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rewritten);
        publishing.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
                connectionString, rewritten.Schema, rewritten.Table, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();
        var store = new RecordingImportedAttachmentStore();
        var sourceObjectIds = new Dictionary<long, long> { [2] = 9 };

        var result = await sut.TryPublishImportedLayerAsync(
            ReplaceRequest(), "honua_data", PolygonLayer(), warnings, null, "job-1", DateTimeOffset.UtcNow, 1,
            connectionString, CancellationToken.None, replacingExistingTarget: true,
            replacedSourceObjectIds: sourceObjectIds, importedAttachmentStore: store);

        result.Should().BeSameAs(rewritten);
        result!.FieldCount.Should().Be(4);
        warnings.Should().BeEmpty();
        store.LayerId.Should().Be(rewritten.StorageLayerId);
        store.SourceObjectIds.Should().BeEquivalentTo(sourceObjectIds);
        store.ImportSource.Should().Be(GeoservicesLayerPublicationService.ComputeAttachmentImportSource(ReplaceRequest()));
        publishing.Verify(service => service.ListPublishedLayersAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        publishing.VerifyAll();
    }

    [Fact]
    public async Task ReimportConflict_WhenFieldRewriteFails_StillRefreshesAndRemaps()
    {
        const string connectionString = "Host=unused";
        var existing = PublishedParcels();
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync(
                connectionString, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", existing.StorageLayerId));
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync(
                connectionString, existing.StorageLayerId, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Field catalog rejected the replacement."));
        publishing.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
                connectionString, existing.Schema, existing.Table, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        publishing.Setup(service => service.ListPublishedLayersAsync(
                connectionString, existing.ServiceName, It.IsAny<CancellationToken>()))
            .ReturnsAsync([existing]);

        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();
        var store = new RecordingImportedAttachmentStore();

        var result = await sut.TryPublishImportedLayerAsync(
            ReplaceRequest(), existing.Schema, PolygonLayer(), warnings, null, "job-1", DateTimeOffset.UtcNow, 1,
            connectionString, CancellationToken.None, replacingExistingTarget: true,
            replacedSourceObjectIds: new Dictionary<long, long> { [1] = 1 }, importedAttachmentStore: store);

        result.Should().BeSameAs(existing);
        warnings.Should().ContainSingle()
            .Which.Should().Be("Published field metadata could not be rewritten for the replaced table.");
        store.Calls.Should().Be(1);
        publishing.VerifyAll();
    }

    [Fact]
    public async Task Reimport_WhenAttachmentRemapFails_ReturnsTheLayerWithAWarning()
    {
        const string connectionString = "Host=unused";
        var published = PublishedParcels();
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync(
                connectionString, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(published);
        var store = new RecordingImportedAttachmentStore { Failure = new IOException("attachment table unavailable") };
        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();

        var result = await sut.TryPublishImportedLayerAsync(
            ReplaceRequest(), published.Schema, PolygonLayer(), warnings, null, "job-1", DateTimeOffset.UtcNow, 1,
            connectionString, CancellationToken.None, replacingExistingTarget: true,
            replacedSourceObjectIds: new Dictionary<long, long> { [2] = 1 }, importedAttachmentStore: store);

        result.Should().BeSameAs(published);
        warnings.Should().ContainSingle()
            .Which.Should().Be($"Existing attachments of layer {published.StorageLayerId} could not be remapped onto the replaced object ids.");
        publishing.Verify(service => service.RewritePublishedLayerFieldsAsync(
            It.IsAny<string>(), It.IsAny<int>(), It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        publishing.VerifyAll();
    }

    [Fact]
    public async Task ReimportConflict_WhenAttachmentRemapIsCancelled_PropagatesWithoutAWarning()
    {
        const string connectionString = "Host=unused";
        var rewritten = PublishedParcels();
        var publishing = new Mock<ILayerPublishingService>(MockBehavior.Strict);
        publishing.Setup(service => service.PublishLayerAsync(
                connectionString, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", rewritten.StorageLayerId));
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync(
                connectionString, rewritten.StorageLayerId, It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rewritten);
        publishing.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
                connectionString, rewritten.Schema, rewritten.Table, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var cancellation = new OperationCanceledException();
        var store = new RecordingImportedAttachmentStore { Failure = cancellation };
        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object);
        var warnings = new List<string>();

        var act = () => sut.TryPublishImportedLayerAsync(
            ReplaceRequest(), rewritten.Schema, PolygonLayer(), warnings, null, "job-1", DateTimeOffset.UtcNow, 1,
            connectionString, CancellationToken.None, replacingExistingTarget: true,
            replacedSourceObjectIds: new Dictionary<long, long> { [2] = 1 }, importedAttachmentStore: store);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(cancellation);
        warnings.Should().BeEmpty();
        publishing.VerifyAll();
    }

    private static GeoservicesImportRequest ReplaceRequest() => new()
    {
        ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
        LayerId = 0,
        TableName = "parcels",
        ServiceName = "planning",
        AutoPublish = true,
        OverwriteExisting = true
    };

    private static GeoservicesLayerInfo PolygonLayer() => new()
    {
        Id = 0,
        Name = "Parcels",
        GeometryType = "esriGeometryPolygon",
        Fields = []
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryPublishImportedLayerAsync_Republish_PurgesEveryCommittedLayer(bool laterLayerFails)
    {
        var committed = new MaterializedFeatureRefreshResult { StorageLayerId = 27, LayerName = "Parcels", Schema = "honua_data", Table = "parcels" };
        var publishing = new Mock<ILayerPublishingService>();
        publishing.Setup(service => service.PublishLayerAsync("Host=unused", It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .ThrowsAsync(new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27));
        publishing.Setup(service => service.RewritePublishedLayerFieldsAsync("Host=unused", 27, It.IsAny<LayerPublishRequest>(), CancellationToken.None))
            .ReturnsAsync(PublishedParcels());
        var refresh = publishing.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
            "Host=unused", "honua_data", "parcels", CancellationToken.None));
        if (laterLayerFails)
            refresh.ThrowsAsync(SnapshotRefreshIncompleteException.ForFailures([committed], [new TimeoutException("budget")]));
        else
            refresh.ReturnsAsync([committed]);
        var caches = new Mock<Honua.Core.Features.Caching.Abstractions.IEditedLayerCacheInvalidator>();
        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing.Object, cacheInvalidator: caches.Object);
        var warnings = new List<string>();

        var result = await sut.TryPublishImportedLayerAsync(new()
        {
            ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
            LayerId = 0,
            TableName = "parcels",
            ServiceName = "planning",
        }, "honua_data", new() { Id = 0, Name = "Parcels", Fields = [] }, warnings, null, "job", DateTimeOffset.UtcNow,
            1, "Host=unused", CancellationToken.None, replacingExistingTarget: true);

        caches.Verify(cache => cache.InvalidateEditedStorageLayerAsync(27, CancellationToken.None), Times.Once);
        if (laterLayerFails)
        {
            result.Should().BeNull();
            warnings.Should().ContainSingle().Which.Should().Be("AutoPublish was requested, but publishing did not complete.");
        }
        else
        {
            result.Should().NotBeNull();
        }
    }

    private static PublishedLayerSummary PublishedParcels(int srid = 4326) => new()
    {
        StorageLayerId = 27,
        LayerName = "Parcels",
        Schema = "honua_data",
        Table = "parcels",
        GeometryType = "MULTIPOLYGON",
        Srid = srid,
        ServiceName = "planning",
        Enabled = true
    };

    [Theory]
    [InlineData(102100, 102100, 102100)]
    [InlineData(null, 102113, 900913)]
    [InlineData(102100, null, 3785)]
    [InlineData(102100, null, null)]
    public async Task RunReconciliationGateAsync_WebMercatorAliasWkids_NormalizesTo3857(
        int? extentWkid,
        int? layerWkid,
        int? targetAndQueriedWkid)
    {
        var reconciliation = new CapturingLayerReconciliationService();
        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance,
            reconciliationService: reconciliation);
        var request = ReplaceRequest() with { TargetSrid = targetAndQueriedWkid };
        var layerInfo = PolygonLayer() with
        {
            SpatialReferenceWkid = layerWkid,
            Extent = WebMercatorExtent(extentWkid)
        };
        BoundingBox? queriedExtent = targetAndQueriedWkid.HasValue
            ? BoundingBox.Create(-1000, -1000, 1000, 1000, targetAndQueriedWkid)
            : null;

        var outcome = await sut.RunReconciliationGateAsync(
            request, "job-wkid", layerInfo, PublishedParcels(3857), CancellationToken.None, queriedSourceExtent: queriedExtent);

        outcome.DataCheckExecuted.Should().BeTrue();
        var captured = reconciliation.CapturedRequest!.Layers.Should().ContainSingle().Subject;
        captured.SourceExtent!.Value.SpatialReferenceId.Should().Be(3857);
        if (targetAndQueriedWkid.HasValue)
        {
            captured.PlannedTargetSrid.Should().Be(3857);
            captured.QueriedSourceExtent!.Value.SpatialReferenceId.Should().Be(3857);
        }
    }

    private static GeoServicesExtent WebMercatorExtent(int? wkid) => new()
    {
        Xmin = -20037508.34,
        Ymin = -20037508.34,
        Xmax = 20037508.34,
        Ymax = 20037508.34,
        SpatialReferenceWkid = wkid
    };

    [Theory]
    [InlineData(102100, null)]
    [InlineData(null, 102100)]
    [InlineData(102113, null)]
    [InlineData(900913, null)]
    [InlineData(3785, null)]
    public void BuildInventoryResourceFromLayerInfo_WebMercatorAliasWkid_NormalizesSridAndCrsUri(
        int? layerWkid,
        int? extentWkid)
    {
        var layerInfo = PolygonLayer() with
        {
            SpatialReferenceWkid = layerWkid,
            Extent = extentWkid.HasValue
                ? new GeoServicesExtent { Xmin = 0, Ymin = 0, Xmax = 10, Ymax = 10, SpatialReferenceWkid = extentWkid }
                : null
        };

        var inventory = GeoservicesLayerPublicationService.BuildInventoryResourceFromLayerInfo(layerInfo);

        var spatialRef = inventory.SpatialReferences.Should().ContainSingle().Subject;
        spatialRef.Srid.Should().Be(3857);
        spatialRef.CrsUri.Should().Be("EPSG:3857");
    }

    private sealed class CapturingLayerReconciliationService : ILayerReconciliationService
    {
        public LayerReconciliationRequest? CapturedRequest { get; private set; }

        public Task<MigrationReconciliationArtifact> ReconcileAsync(
            LayerReconciliationRequest request,
            CancellationToken cancellationToken = default)
        {
            CapturedRequest = request;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new MigrationReconciliationArtifact
            {
                RunId = request.RunId,
                SourceKind = request.SourceKind,
                Classification = MigrationReconciliationClassifications.Pass,
                StartedAt = now,
                CompletedAt = now,
                Summary = new MigrationReconciliationSummary { LayerCount = request.Layers.Count, PassCount = request.Layers.Count },
                Options = request.Options
            });
        }
    }

    private sealed class RecordingImportedAttachmentStore : IImportedAttachmentStore
    {
        public int Calls { get; private set; }

        public int? LayerId { get; private set; }

        public string? ImportSource { get; private set; }

        public IReadOnlyDictionary<long, long>? SourceObjectIds { get; private set; }

        public Exception? Failure { get; init; }

        public Task RemapImportedAttachmentsAsync(
            ImportedAttachmentRemap remap,
            CancellationToken cancellationToken)
        {
            Calls++;
            LayerId = remap.LayerId;
            ImportSource = remap.ImportSource;
            SourceObjectIds = remap.SourceObjectIds;
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }

        public Task<bool> HasLegacyAttachmentsAsync(int layerId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<Attachment> UploadImportedAsync(
            int layerId, long featureId, string source, long sourceParentId, long sourceAttachmentId,
            Guid generation, string filename, string contentType, Stream content, string? keywords,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> CompleteImportAsync(int layerId, Guid generation, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task TryPublishImportedLayerAsync_LayerPublishingExceptionWithoutTarget_LogsAutoPublishFailed()
    {
        var failure = new LayerPublishingException(LayerPublishingErrorKind.Unprocessable, "Column mapping invalid.");
        var (logger, entries) = RecordingLoggerProxy.Create();
        var publishing = ThrowingLayerPublishingProxy.Create(failure);
        var sut = new GeoservicesLayerPublicationService(logger, publishing);
        var warnings = new List<string>();

        var result = await sut.TryPublishImportedLayerAsync(
            new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/rest/services/Planning/FeatureServer",
                LayerId = 0,
                TableName = "parcels",
                ServiceName = "planning",
                AutoPublish = true
            },
            "honua_data",
            new GeoservicesLayerInfo { Id = 0, Name = "Parcels", Fields = [] },
            warnings,
            null,
            "job-1",
            DateTimeOffset.UtcNow,
            1,
            "Host=unused",
            CancellationToken.None);

        result.Should().BeNull();
        warnings.Should().ContainSingle().Which.Should().Be("AutoPublish was requested, but publishing did not complete.");
        entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.EventId.Id == 7832
            && ReferenceEquals(entry.Exception, failure));
    }

    [Fact]
    public async Task RunReconciliationGateAsync_SanitizedSubtypeFieldName_ProducesNoSubtypeFieldMismatch()
    {
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph { Resources = [BuildSanitizedSubtypePublishedResource()] },
            "etag-1",
            DateTimeOffset.UtcNow);
        var sut = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance,
            reconciliationService: new PassingReconciliationService(),
            metadataGraphStore: new StubMetadataGraphStore(snapshot));

        var outcome = await sut.RunReconciliationGateAsync(
            new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/rest/services/Roads/FeatureServer",
                LayerId = 0,
                TableName = "roads",
                ServiceName = "roads"
            },
            "job-subtypes",
            BuildSanitizedSubtypeLayerInfo(),
            PublishedParcels(),
            CancellationToken.None);

        outcome.CatalogCheckExecuted.Should().BeTrue();
        outcome.CatalogReport.Should().NotBeNull();
        outcome.CatalogReport!.Resources.SelectMany(resource => resource.Findings)
            .Should().NotContain(finding => finding.Code == MigrationCatalogReconciliationCodes.SubtypeFieldMismatch);
    }

    private static GeoservicesLayerInfo BuildSanitizedSubtypeLayerInfo() => new()
    {
        Id = 0,
        Name = "Roads",
        GeometryType = "esriGeometryPolyline",
        Fields =
        [
            new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeOID" },
            new GeoservicesFieldInfo { Name = "gis.roads.SUBTYPE_CD", Type = "esriFieldTypeInteger" }
        ],
        Subtypes = BuildHighwaySubtypes("gis.roads.SUBTYPE_CD")
    };

    private static MetadataV2Object BuildSanitizedSubtypePublishedResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-27", Name = "Roads" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "gis_roads_subtype_cd", Type = MetadataV2FieldType.Integer }
        ],
        Subtypes = BuildHighwaySubtypes("gis_roads_subtype_cd")
    };

    private static MetadataV2Subtypes BuildHighwaySubtypes(string subtypeField) => new()
    {
        SubtypeField = subtypeField,
        DefaultSubtypeCode = JsonSerializer.SerializeToElement(1),
        Subtypes =
        [
            new MetadataV2Subtype
            {
                Code = JsonSerializer.SerializeToElement(1),
                Name = "Highway"
            }
        ]
    };

#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class RecordingLoggerProxy : DispatchProxy
    {
        private readonly List<(LogLevel Level, EventId EventId, Exception? Exception)> _entries = [];

        public static (ILogger<GeoservicesLayerPublicationService> Logger, List<(LogLevel Level, EventId EventId, Exception? Exception)> Entries) Create()
        {
            var logger = DispatchProxy.Create<ILogger<GeoservicesLayerPublicationService>, RecordingLoggerProxy>();
            return (logger, ((RecordingLoggerProxy)(object)logger)._entries);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILogger.IsEnabled)) return true;
            if (targetMethod?.Name == nameof(ILogger.Log) && args is { Length: >= 4 })
            {
                _entries.Add(((LogLevel)args[0]!, (EventId)args[1]!, args[3] as Exception));
            }

            return null;
        }
    }

    private class ThrowingLayerPublishingProxy : DispatchProxy
    {
        private Exception _failure = new InvalidOperationException();

        public static ILayerPublishingService Create(Exception failure)
        {
            var service = DispatchProxy.Create<ILayerPublishingService, ThrowingLayerPublishingProxy>();
            ((ThrowingLayerPublishingProxy)(object)service)._failure = failure;
            return service;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(ILayerPublishingService.PublishLayerAsync)
                ? Task.FromException<PublishedLayerSummary>(_failure)
                : throw new NotSupportedException(targetMethod?.Name);
    }
#pragma warning restore CA1852

    private sealed class PassingReconciliationService : ILayerReconciliationService
    {
        public Task<MigrationReconciliationArtifact> ReconcileAsync(
            LayerReconciliationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new MigrationReconciliationArtifact
            {
                RunId = request.RunId,
                SourceKind = MigrationSourceKinds.GeoServicesRest,
                Classification = MigrationReconciliationClassifications.Pass,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Summary = new MigrationReconciliationSummary { LayerCount = 1, PassCount = 1 },
                Options = new LayerReconciliationOptions(),
                Layers = []
            });
    }

    private sealed class StubMetadataGraphStore(MetadataV2GraphSnapshot snapshot)
        : IMetadataV2GraphStore, IMetadataV2GraphWriteBaseReader
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph, string? expectedEtag, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision, string? expectedCurrentEtag, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MetadataV2GraphSnapshot?> TryGetPersistedCurrentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
