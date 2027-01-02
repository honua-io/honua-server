// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesRelationshipApplyTests
{
    [Theory]
    [InlineData("layer", "layer:1", true)]
    [InlineData("layer", "layer:1", false)]
    [InlineData("table", "layer:1", true)]
    [InlineData("table", "table:1", false)]
    [InlineData("table", "resource:Inspections:table:1", true)]
    [InlineData("layer", "resource:Inspections:layer:1", false)]
    public async Task ApplyRelationshipsAsync_ServiceLocalIdsResolveWithinOriginService(
        string relatedKind, string relatedToken, bool foreignFirst)
    {
        MigrationRelationshipApplyRequest[]? captured = null;
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        writer.Setup(w => w.EnsureRelationshipsAsync(
                It.IsAny<string>(), It.IsAny<IMetadataV2GraphStore?>(),
                It.IsAny<MigrationRelationshipApplyRequest[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, IMetadataV2GraphStore?, MigrationRelationshipApplyRequest[], CancellationToken>(
                (_, _, requests, _) =>
                {
                    captured = requests;
                    return Task.FromResult(Array.Empty<MigrationRelationshipApplyOutcome>());
                });
        var manifest = BuildManifestWithRelationship("resource:Inspections:layer:0", relatedToken,
            "1:N", 3, MigrationManifestRelationshipClassifications.Assisted);
        var origin = manifest.TargetResources[0];
        var related = manifest.TargetResources[1] with { SourceResourceId = $"resource:Inspections:{relatedKind}:1" };
        // Case-distinct service names must not collapse onto the origin either.
        var foreign = related with { SourceResourceId = "resource:inspections:layer:1" };
        manifest = manifest with
        {
            TargetResources = foreignFirst ? [foreign, origin, related] : [origin, related, foreign]
        };

        await CreateService(writer.Object).ApplyRelationshipsAsync(manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [origin.SourceResourceId] = 200,
                [related.SourceResourceId] = 201,
                [foreign.SourceResourceId] = 999
            }, graphStore: null);

        captured.Should().NotBeNull();
        var request = captured!.Should().ContainSingle().Subject;
        request.OriginLayerId.Should().Be(200);
        request.RelatedLayerId.Should().Be(201);
        request.OriginKeyField.Should().Be("INSPECTION_ID");
        request.DestinationKeyField.Should().Be("INSPECTION_ID");
    }

    [Theory]
    [InlineData("layer:1")]
    [InlineData("resource:Other:layer:1")]
    public async Task ApplyRelationshipsAsync_ForeignServiceDoesNotSubstituteForMissingRelatedTable(string relatedToken)
    {
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        var manifest = BuildManifestWithRelationship("resource:Inspections:layer:0", relatedToken,
            "1:N", 3, MigrationManifestRelationshipClassifications.Assisted);
        var origin = manifest.TargetResources[0];
        var foreign = manifest.TargetResources[1] with { SourceResourceId = "resource:Other:layer:1" };
        manifest = manifest with { TargetResources = [foreign, origin] };

        var outcomes = await CreateService(writer.Object).ApplyRelationshipsAsync(manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [origin.SourceResourceId] = 200,
                [foreign.SourceResourceId] = 999
            }, graphStore: null);

        var outcome = outcomes.Should().ContainSingle().Which;
        outcome.Message.Should().Contain("origin service");
        outcome.Deferred.Should().BeTrue();
        writer.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyRelationshipsAsync_AmbiguousLayerAndTableIdsAreDeferredRegardlessOfOrder(bool tableFirst)
    {
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        var manifest = BuildManifestWithRelationship("resource:Inspections:layer:0", "layer:1",
            "1:N", 3, MigrationManifestRelationshipClassifications.Assisted);
        var origin = manifest.TargetResources[0];
        var layer = manifest.TargetResources[1];
        var table = layer with { SourceResourceId = "resource:Inspections:table:1" };
        manifest = manifest with
        {
            TargetResources = tableFirst ? [origin, table, layer] : [origin, layer, table]
        };

        var outcomes = await CreateService(writer.Object).ApplyRelationshipsAsync(manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [origin.SourceResourceId] = 200,
                [layer.SourceResourceId] = 201,
                [table.SourceResourceId] = 202
            }, graphStore: null);

        var outcome = outcomes.Should().ContainSingle().Which;
        outcome.Message.Should().Contain("uniquely resolved");
        outcome.Deferred.Should().BeTrue();
        writer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyRelationshipsAsync_AutomatedRelationshipWithResolvedLayers_RoutesApplyRequest()
    {
        MigrationRelationshipApplyRequest[]? captured = null;
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        writer.Setup(w => w.EnsureRelationshipsAsync(
                It.IsAny<string>(),
                It.IsAny<IMetadataV2GraphStore?>(),
                It.IsAny<MigrationRelationshipApplyRequest[]>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, IMetadataV2GraphStore?, MigrationRelationshipApplyRequest[], CancellationToken>(
                (_, _, requests, _) =>
                {
                    captured = requests;
                    return Task.FromResult(requests.Select(r => new MigrationRelationshipApplyOutcome
                    {
                        SourceRelationshipId = r.SourceRelationshipId,
                        Outcome = MigrationCatalogWriteOutcome.Created,
                        Message = "applied",
                        TargetRelationshipRef = $"rel-{r.OriginLayerId}-{r.GeoServicesRelationshipId ?? 0}"
                    }).ToArray());
                });

        var service = CreateService(writer.Object);
        var manifest = BuildManifestWithRelationship(
            originResourceId: "resource:Inspections:layer:0",
            relatedSourceLayerToken: "layer:1",
            cardinality: "1:N",
            geoServicesRelationshipId: 3,
            classification: MigrationManifestRelationshipClassifications.Assisted);

        var outcomes = await service.ApplyRelationshipsAsync(
            manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["resource:Inspections:layer:0"] = 200,
                ["resource:Inspections:layer:1"] = 201
            },
            graphStore: null,
            CancellationToken.None);

        outcomes.Should().ContainSingle().Which.Outcome.Should().Be(MigrationCatalogWriteOutcome.Created);
        captured.Should().NotBeNull();
        var request = captured!.Should().ContainSingle().Subject;
        request.OriginLayerId.Should().Be(200);
        request.RelatedLayerId.Should().Be(201);
        request.OriginKeyField.Should().Be("INSPECTION_ID");
        request.DestinationKeyField.Should().Be("INSPECTION_ID");
        request.GeoServicesRelationshipId.Should().Be(3);
        request.Cardinality.Should().Be("1:N");
        request.Role.Should().Be("esriRelRoleOrigin");
    }

    [Fact]
    public async Task ApplyRelationshipsAsync_RelatedLayerNotInPublishedMap_RecordsSkippedOutcome()
    {
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        // Strict: the writer must NOT be called when both sides cannot be resolved.

        var service = CreateService(writer.Object);
        var manifest = BuildManifestWithRelationship(
            originResourceId: "resource:Inspections:layer:0",
            relatedSourceLayerToken: "layer:99",
            cardinality: "1:N",
            geoServicesRelationshipId: 3,
            classification: MigrationManifestRelationshipClassifications.Assisted);

        var outcomes = await service.ApplyRelationshipsAsync(
            manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["resource:Inspections:layer:0"] = 200
            },
            graphStore: null,
            CancellationToken.None);

        outcomes.Should().ContainSingle()
            .Which.Message.Should().Contain("Related layer", "the related layer was not in the published map");
        writer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyRelationshipsAsync_ManualReviewClassification_IsDeferredNotSilentlyDropped()
    {
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        var service = CreateService(writer.Object);
        var manifest = BuildManifestWithRelationship(
            originResourceId: "resource:Inspections:layer:0",
            relatedSourceLayerToken: "layer:1",
            cardinality: "1:N",
            geoServicesRelationshipId: 5,
            classification: MigrationManifestRelationshipClassifications.ManualReview);

        var outcomes = await service.ApplyRelationshipsAsync(
            manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["resource:Inspections:layer:0"] = 200,
                ["resource:Inspections:layer:1"] = 201
            },
            graphStore: null,
            CancellationToken.None);

        var outcome = outcomes.Should().ContainSingle().Subject;
        outcome.Deferred.Should().BeTrue();
        outcome.Message.Should().Contain(MigrationManifestRelationshipClassifications.ManualReview);
        // The origin layer is in the published map, so the deferred outcome carries a usable
        // target reference for the operator to act on.
        outcome.TargetRelationshipRef.Should().Be("rel-200-5");

        // Still never persisted: the writer is not called for a relationship this slice cannot
        // recreate.
        writer.VerifyNoOtherCalls();
    }

    [UnitTest]
    public async Task ApplyRelationshipsAsync_AssistedComposite_PreservesOwnershipAndReviewReceipt()
    {
        MigrationRelationshipApplyRequest[]? captured = null;
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        writer.Setup(w => w.EnsureRelationshipsAsync(
                It.IsAny<string>(),
                It.IsAny<IMetadataV2GraphStore?>(),
                It.IsAny<MigrationRelationshipApplyRequest[]>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, IMetadataV2GraphStore?, MigrationRelationshipApplyRequest[], CancellationToken>(
                (_, _, requests, _) =>
                {
                    captured = requests;
                    return Task.FromResult(Array.Empty<MigrationRelationshipApplyOutcome>());
                });

        var manifest = BuildManifestWithRelationship(
            originResourceId: "resource:Inspections:layer:0",
            relatedSourceLayerToken: "layer:1",
            cardinality: "1:N",
            geoServicesRelationshipId: 3,
            classification: MigrationManifestRelationshipClassifications.Assisted,
            relationshipType: "composite");
        var origin = manifest.TargetResources[0];
        var related = manifest.TargetResources[1];
        var review = new MigrationManifestReviewItem
        {
            SourceId = "relationship:3",
            Kind = "relationship",
            Code = "ownership-unsupported",
            Severity = "manual-review",
            Reason = "Composite ownership edits are not supported."
        };
        manifest = manifest with
        {
            ManualReviewItems = [review],
            TargetResources =
            [
                origin,
                related with
                {
                    Relationships =
                    [
                        origin.Relationships[0] with
                        {
                            SourceRelationshipId = "3-destination",
                            SourceResourceId = related.SourceResourceId,
                            Role = "esriRelRoleDestination",
                            RelatedLayerIds = ["layer:0"]
                        }
                    ]
                }
            ]
        };

        await CreateService(writer.Object).ApplyRelationshipsAsync(
            manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["resource:Inspections:layer:0"] = 200,
                ["resource:Inspections:layer:1"] = 201
            },
            graphStore: null,
            CancellationToken.None);

        captured.Should().NotBeNull();
        captured.Should().HaveCount(2);
        captured.Should().OnlyContain(request => request.Composite);
        captured.Select(request => request.Role).Should().BeEquivalentTo("esriRelRoleOrigin", "esriRelRoleDestination");
        captured.Should().OnlyContain(request =>
            request.OriginKeyField == "INSPECTION_ID" && request.DestinationKeyField == "INSPECTION_ID");
        captured.Should().Contain(request => request.OriginLayerId == 200 && request.RelatedLayerId == 201);
        captured.Should().Contain(request => request.OriginLayerId == 201 && request.RelatedLayerId == 200);
        manifest.TargetResources[0].Relationships[0].Classification.Should().Be(MigrationManifestRelationshipClassifications.Assisted);
        manifest.TargetResources[0].Relationships[0].RelationshipType.Should().Be("composite");
        manifest.ManualReviewItems.Should().ContainSingle().Which.Should().BeSameAs(review);
    }

    [UnitTest]
    public async Task ApplyRelationshipsAsync_ManualReviewComposite_StaysDeferredWithoutSimpleRewrite()
    {
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        var manifest = BuildManifestWithRelationship(
            originResourceId: "resource:Inspections:layer:0",
            relatedSourceLayerToken: "layer:1",
            cardinality: "1:N",
            geoServicesRelationshipId: 3,
            classification: MigrationManifestRelationshipClassifications.ManualReview,
            relationshipType: "composite");

        var outcomes = await CreateService(writer.Object).ApplyRelationshipsAsync(
            manifest,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["resource:Inspections:layer:0"] = 200,
                ["resource:Inspections:layer:1"] = 201
            },
            graphStore: null,
            CancellationToken.None);

        var outcome = outcomes.Should().ContainSingle().Subject;
        outcome.Deferred.Should().BeTrue();
        outcome.Message.Should().Contain(MigrationManifestRelationshipClassifications.ManualReview);
        manifest.TargetResources[0].Relationships[0].Classification.Should().Be(MigrationManifestRelationshipClassifications.ManualReview);
        manifest.TargetResources[0].Relationships[0].RelationshipType.Should().Be("composite");
        writer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyRelationshipsAsync_NonGeoServicesSource_ReturnsEmpty()
    {
        var writer = new Mock<IMigrationCatalogWriter>(MockBehavior.Strict);
        var service = CreateService(writer.Object);
        var manifest = new MigrationManifestArtifact
        {
            SourceKind = "geoserver-rest",
            Source = new MigrationSourceIdentity { DisplayName = "GeoServer", BaseUrl = "http://example.com/geoserver" },
            Summary = new MigrationManifestSummary()
        };

        var outcomes = await service.ApplyRelationshipsAsync(
            manifest,
            new Dictionary<string, int>(StringComparer.Ordinal),
            graphStore: null,
            CancellationToken.None);

        outcomes.Should().BeEmpty();
        writer.VerifyNoOtherCalls();
    }

    private static MigrationManifestArtifact BuildManifestWithRelationship(
        string originResourceId,
        string relatedSourceLayerToken,
        string cardinality,
        int geoServicesRelationshipId,
        string classification,
        string relationshipType = "simple")
    {
        var compatibility = new MigrationCompatibilityAssessment
        {
            Level = "compatible",
            Reason = "Test"
        };
        var origin = new MigrationManifestTargetResource
        {
            SourceResourceId = originResourceId,
            SourceKind = "layer",
            Action = "publish",
            TargetResourceId = "target:resource:inspections:inspection-points",
            TargetServiceName = "inspections",
            TargetResourceName = "inspection-points",
            Relationships =
            [
                new MigrationManifestRelationshipRecord
                {
                    SourceRelationshipId = geoServicesRelationshipId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    SourceResourceId = originResourceId,
                    Name = "Photos",
                    Cardinality = cardinality,
                    RelationshipType = relationshipType,
                    RelatedLayerIds = [relatedSourceLayerToken],
                    Role = "esriRelRoleOrigin",
                    OriginKeyField = "INSPECTION_ID",
                    DestinationKeyField = "INSPECTION_ID",
                    GeoServicesRelationshipId = geoServicesRelationshipId,
                    Classification = classification,
                    TargetRelationshipRef = classification != MigrationManifestRelationshipClassifications.ManualReview
                        ? $"target:relationship:inspections:inspection-points:{geoServicesRelationshipId}"
                        : null
                }
            ],
            Compatibility = compatibility
        };
        var related = new MigrationManifestTargetResource
        {
            SourceResourceId = "resource:Inspections:layer:1",
            SourceKind = "table",
            Action = "publish",
            TargetResourceId = "target:resource:inspections:inspection-photos",
            TargetServiceName = "inspections",
            TargetResourceName = "inspection-photos",
            Compatibility = compatibility
        };

        return new MigrationManifestArtifact
        {
            SourceKind = "geoservices-rest",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "Inspections",
                BaseUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer"
            },
            Summary = new MigrationManifestSummary
            {
                SourceResourceCount = 2,
                TargetResourceCount = 2
            },
            TargetResources = [origin, related]
        };
    }

    private static GeoservicesImportService CreateService(IMigrationCatalogWriter catalogWriter)
    {
        var httpClient = new HttpClient(new NoopHandler());
        var restClient = new GeoServicesRestClient(
            httpClient,
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var connectionProvider = new Mock<IAdoNetDatabaseConnectionProvider>(MockBehavior.Loose);
        connectionProvider.Setup(p => p.GetConnectionString()).Returns("Host=localhost;Database=test");
        var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Loose);

        return new GeoservicesImportService(
            restClient,
            connectionProvider.Object,
            crsRegistry.Object,
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance),
            catalogWriter: catalogWriter);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(null)]
    public void ResolveRelationshipId_NonPositiveOrMissingGeoServicesId_ReturnsDeterministicPositiveId(int? sourceId)
    {
        var request = new MigrationRelationshipApplyRequest
        {
            SourceRelationshipId = "rel-origin-0",
            OriginLayerId = 200,
            RelatedLayerId = 201,
            OriginKeyField = "PARENT_ID",
            DestinationKeyField = "ID",
            Cardinality = "1:N",
            Role = "origin",
            GeoServicesRelationshipId = sourceId
        };

        var resolved = PostgresMigrationCatalogWriter.ResolveRelationshipId(request);
        resolved.Should().BeGreaterThan(0);
        PostgresMigrationCatalogWriter.ResolveRelationshipId(request).Should().Be(resolved);
    }

    [Fact]
    public void ResolveRelationshipId_PositiveGeoServicesId_PreservesSourceId()
    {
        var request = new MigrationRelationshipApplyRequest
        {
            SourceRelationshipId = "rel-origin-3",
            OriginLayerId = 200,
            RelatedLayerId = 201,
            OriginKeyField = "PARENT_ID",
            DestinationKeyField = "ID",
            Cardinality = "1:N",
            Role = "origin",
            GeoServicesRelationshipId = 3
        };

        PostgresMigrationCatalogWriter.ResolveRelationshipId(request).Should().Be(3);
    }

    [UnitTest]
    public async Task ApplyRelationshipGraphPatchAsync_NonCompositeSharedSourceIdAcrossOrigins_RetainsBothOutcomes()
    {
        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-10", Name = "layer-10" },
                    SchemaFields = [new MetadataV2Field { Name = "Join_ID", Type = MetadataV2FieldType.Integer }]
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-11", Name = "layer-11" },
                    SchemaFields = [new MetadataV2Field { Name = "Join_ID", Type = MetadataV2FieldType.Integer }]
                }
            ]
        };
        var store = new SingleSnapshotGraphStore(new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UnixEpoch));
        MigrationRelationshipApplyRequest[] requests =
        [
            BuildSimpleReciprocalRequest(10, 11, "esriRelRoleOrigin"),
            BuildSimpleReciprocalRequest(11, 10, "esriRelRoleDestination")
        ];

        var outcomes = await PostgresMigrationCatalogWriter.ApplyRelationshipGraphPatchAsync(
            store,
            requests,
            CancellationToken.None);

        outcomes.Should().HaveCount(2);
        outcomes.Values.Should().Contain(o => o.Message.Contains("res-layer-10", StringComparison.Ordinal));
        outcomes.Values.Should().Contain(o => o.Message.Contains("res-layer-11", StringComparison.Ordinal));
    }

    [UnitTest]
    public void MaterializeRelationshipOutcomes_NonCompositeSharedSourceIdAcrossOrigins_PreservesDistinctTargetRefs()
    {
        MigrationRelationshipApplyRequest[] requests =
        [
            BuildSimpleReciprocalRequest(10, 11, "esriRelRoleOrigin"),
            BuildSimpleReciprocalRequest(11, 10, "esriRelRoleDestination")
        ];
        var outcomeKeyMethod = typeof(PostgresMigrationCatalogWriter).GetMethod(
            "RelationshipScope",
            BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(MigrationRelationshipApplyRequest)])!;
        var materializeMethod = typeof(PostgresMigrationCatalogWriter).GetMethod(
            "MaterializeRelationshipOutcomes",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var decisions = new Dictionary<string, MigrationRelationshipApplyOutcome>(StringComparer.Ordinal);
        foreach (var req in requests)
        {
            var key = (string)outcomeKeyMethod.Invoke(null, [req])!;
            decisions[key] = new MigrationRelationshipApplyOutcome
            {
                SourceRelationshipId = req.SourceRelationshipId,
                Outcome = MigrationCatalogWriteOutcome.Created,
                Message = $"applied-{req.OriginLayerId}",
                TargetRelationshipRef = $"rel-{req.OriginLayerId}-0"
            };
        }

        var materialized = (MigrationRelationshipApplyOutcome[])materializeMethod.Invoke(null, [requests, decisions])!;

        materialized.Select(static o => o.TargetRelationshipRef).Should().Equal("rel-10-0", "rel-11-0");
        materialized.Select(static o => o.Message).Should().Equal("applied-10", "applied-11");
    }

    private static MigrationRelationshipApplyRequest BuildSimpleReciprocalRequest(
        int originLayerId,
        int relatedLayerId,
        string role)
        => new()
        {
            SourceRelationshipId = "0",
            GeoServicesRelationshipId = 0,
            Name = "Reciprocal",
            OriginLayerId = originLayerId,
            RelatedLayerId = relatedLayerId,
            OriginKeyField = "Join_ID",
            DestinationKeyField = "Join_ID",
            Role = role,
            Cardinality = "1:N",
            Composite = false
        };

    private sealed class SingleSnapshotGraphStore(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphStore
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new MetadataV2GraphSnapshot(graph, "saved", DateTimeOffset.UnixEpoch));

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoopHandler : HttpMessageHandler
    {
        // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that invokes
        // this handler; it is disposed by the caller, not here (cs/local-not-disposed false positive).
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotImplemented));
    }
}
