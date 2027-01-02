// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesLayerPublicationServiceTests
{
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
