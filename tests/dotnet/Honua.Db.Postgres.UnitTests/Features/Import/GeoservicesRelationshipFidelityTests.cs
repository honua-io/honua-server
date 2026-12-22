// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesRelationshipFidelityTests
{
    [Fact]
    public async Task ScanSourceAsync_SimpleRelationshipWithCardinalityAndKeyField_EmitsAutomatedFidelity()
    {
        var responses = BuildResponses(
            relationshipsJson: "[{\"id\":2,\"name\":\"InspectionPhotos\",\"cardinality\":\"esriRelCardinalityOneToMany\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"INSPECTION_ID\",\"relatedTableId\":3}]");
        var service = CreateService(new FixtureHttpHandler(responses));

        var artifact = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
            TimeoutSeconds = 5
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        var record = artifact.FidelityClassifications.Should().ContainSingle(r =>
            r.SourceId == resource.Id && r.Category == "relationships").Subject;
        record.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.Automated);
        record.Code.Should().Be(ImportCompatibilityCodes.Compatible);
        record.Id.Should().Be($"classification:{resource.Id}:relationship:2");
        record.Metadata["relationshipId"].Should().Be("2");
        record.Metadata["name"].Should().Be("InspectionPhotos");
        record.Metadata["cardinality"].Should().Be("esriRelCardinalityOneToMany");
        record.Metadata["role"].Should().Be("esriRelRoleOrigin");
        record.Metadata["originKeyField"].Should().Be("INSPECTION_ID");
        record.Metadata.Should().NotContainKey("destinationKeyField");
        record.Metadata["relatedLayerIds"].Should().Be("layer:3");
    }

    [Fact]
    public async Task ScanSourceAsync_PairedOriginAndDestinationRelationships_ResolvesDistinctKeyFields()
    {
        var rootJson = "{" +
            "\"currentVersion\":11.2," +
            "\"serviceDescription\":\"Relationships Test\"," +
            "\"capabilities\":\"Query\"," +
            "\"layers\":[{\"id\":0,\"name\":\"Inspections\"}]," +
            "\"tables\":[{\"id\":3,\"name\":\"Photos\"}]" +
            "}";
        var originLayerJson = "{" +
            "\"id\":0,\"name\":\"Inspections\"," +
            "\"geometryType\":\"esriGeometryPoint\"," +
            "\"capabilities\":\"Query\"," +
            "\"spatialReference\":{\"wkid\":3857}," +
            "\"relationships\":[{\"id\":2,\"name\":\"InspectionPhotos\",\"cardinality\":\"esriRelCardinalityOneToMany\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"GlobalID\",\"relatedTableId\":3}]," +
            "\"drawingInfo\":{\"renderer\":{\"type\":\"simple\"}}," +
            "\"fields\":[{\"name\":\"OBJECTID\",\"type\":\"esriFieldTypeOID\"},{\"name\":\"GlobalID\",\"type\":\"esriFieldTypeGlobalID\"}]" +
            "}";
        var destTableJson = "{" +
            "\"id\":3,\"name\":\"Photos\"," +
            "\"capabilities\":\"Query\"," +
            "\"relationships\":[{\"id\":2,\"name\":\"InspectionPhotos\",\"cardinality\":\"esriRelCardinalityOneToMany\",\"role\":\"esriRelRoleDestination\",\"keyField\":\"ParentGlobalID\",\"relatedTableId\":0}]," +
            "\"fields\":[{\"name\":\"OBJECTID\",\"type\":\"esriFieldTypeOID\"},{\"name\":\"ParentGlobalID\",\"type\":\"esriFieldTypeGUID\"}]" +
            "}";
        var responses = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/arcgis/rest/services/Inspections/FeatureServer?f=json"] = rootJson,
            ["/arcgis/rest/services/Inspections/FeatureServer/0?f=json"] = originLayerJson,
            ["/arcgis/rest/services/Inspections/FeatureServer/0/query?where=1%3D1&returnCountOnly=true&f=json"] = "{\"count\":1}",
            ["/arcgis/rest/services/Inspections/FeatureServer/3?f=json"] = destTableJson,
            ["/arcgis/rest/services/Inspections/FeatureServer/3/query?where=1%3D1&returnCountOnly=true&f=json"] = "{\"count\":2}"
        };
        var service = CreateService(new FixtureHttpHandler(responses));

        var artifact = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
            TimeoutSeconds = 5
        });

        var originRecord = artifact.FidelityClassifications.Should().ContainSingle(r =>
            r.SourceId == "resource:Inspections:layer:0" && r.Category == "relationships").Subject;
        originRecord.Metadata["originKeyField"].Should().Be("GlobalID");
        originRecord.Metadata["destinationKeyField"].Should().Be("ParentGlobalID");

        var destRecord = artifact.FidelityClassifications.Should().ContainSingle(r =>
            r.SourceId == "resource:Inspections:table:3" && r.Category == "relationships").Subject;
        destRecord.Metadata["destinationKeyField"].Should().Be("ParentGlobalID");
        destRecord.Metadata["originKeyField"].Should().Be("GlobalID");
    }

    [Fact]
    public async Task ScanSourceAsync_CompositeRelationship_EmitsManualReviewFidelity()
    {
        var responses = BuildResponses(
            relationshipsJson: "[{\"id\":4,\"name\":\"OwnsParts\",\"cardinality\":\"esriRelCardinalityOneToMany\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"PARENT_ID\",\"relatedTableId\":5,\"composite\":true}]");
        var service = CreateService(new FixtureHttpHandler(responses));

        var artifact = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
            TimeoutSeconds = 5
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        var record = artifact.FidelityClassifications.Should().ContainSingle(r =>
            r.SourceId == resource.Id && r.Category == "relationships").Subject;
        record.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        record.Code.Should().Be(ImportCompatibilityCodes.GeoServicesRelationshipsManualReview);
        record.Metadata["relationshipType"].Should().Be("composite");
    }

    [Fact]
    public async Task ScanSourceAsync_ManyToManyRelationship_EmitsManualReviewFidelity()
    {
        var responses = BuildResponses(
            relationshipsJson: "[{\"id\":6,\"name\":\"JunctionLink\",\"cardinality\":\"esriRelCardinalityManyToMany\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"LINK_ID\",\"relatedTableId\":7}]");
        var service = CreateService(new FixtureHttpHandler(responses));

        var artifact = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
            TimeoutSeconds = 5
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        var record = artifact.FidelityClassifications.Should().ContainSingle(r =>
            r.SourceId == resource.Id && r.Category == "relationships").Subject;
        record.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        record.Code.Should().Be(ImportCompatibilityCodes.GeoServicesRelationshipsManualReview);
        record.Metadata["cardinality"].Should().Be("esriRelCardinalityManyToMany");
    }

    [Fact]
    public async Task ScanSourceAsync_MultipleRelationshipsOnSameLayer_EmitsOneRecordPerEntry()
    {
        var responses = BuildResponses(
            relationshipsJson:
                "[{\"id\":2,\"name\":\"Photos\",\"cardinality\":\"esriRelCardinalityOneToMany\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"INSPECTION_ID\",\"relatedTableId\":3}," +
                "{\"id\":4,\"name\":\"OwnsParts\",\"cardinality\":\"esriRelCardinalityOneToMany\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"PARENT_ID\",\"relatedTableId\":5,\"composite\":true}]");
        var service = CreateService(new FixtureHttpHandler(responses));

        var artifact = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
            TimeoutSeconds = 5
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        var records = artifact.FidelityClassifications
            .Where(r => r.SourceId == resource.Id && r.Category == "relationships")
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .ToArray();
        records.Should().HaveCount(2);
        records[0].Id.Should().Be($"classification:{resource.Id}:relationship:2");
        records[0].AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.Automated);
        records[1].Id.Should().Be($"classification:{resource.Id}:relationship:4");
        records[1].AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
    }

    [Fact]
    public async Task ScanSourceAsync_RelationshipInfosArray_IsHonouredAsAlternateSpelling()
    {
        // Some MapServer layers expose relationships under "relationshipInfos"
        // instead of "relationships"; the scanner accepts both.
        var responses = BuildResponses(
            relationshipsJson: "[]",
            relationshipInfosJson: "[{\"id\":9,\"name\":\"Lineage\",\"cardinality\":\"esriRelCardinalityOneToOne\",\"role\":\"esriRelRoleOrigin\",\"keyField\":\"PREDECESSOR_ID\",\"relatedTableId\":4}]");
        var service = CreateService(new FixtureHttpHandler(responses));

        var artifact = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Inspections/FeatureServer",
            TimeoutSeconds = 5
        });

        var resource = artifact.Resources.Should().ContainSingle().Subject;
        var record = artifact.FidelityClassifications.Should().ContainSingle(r =>
            r.SourceId == resource.Id && r.Category == "relationships").Subject;
        record.Metadata["relationshipId"].Should().Be("9");
        record.Metadata["cardinality"].Should().Be("esriRelCardinalityOneToOne");
        record.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.Automated);
    }

    private static Dictionary<string, string> BuildResponses(
        string relationshipsJson,
        string? relationshipInfosJson = null)
    {
        var rootJson = "{" +
            "\"currentVersion\":11.2," +
            "\"serviceDescription\":\"Relationships Test\"," +
            "\"capabilities\":\"Query\"," +
            "\"layers\":[{\"id\":0,\"name\":\"Inspections\"}]" +
            "}";

        var relationshipFragment = relationshipInfosJson == null
            ? $"\"relationships\":{relationshipsJson}"
            : $"\"relationships\":{relationshipsJson},\"relationshipInfos\":{relationshipInfosJson}";

        var layerJson = "{" +
            "\"id\":0,\"name\":\"Inspections\"," +
            "\"geometryType\":\"esriGeometryPoint\"," +
            "\"capabilities\":\"Query\"," +
            "\"spatialReference\":{\"wkid\":3857}," +
            relationshipFragment + "," +
            "\"drawingInfo\":{\"renderer\":{\"type\":\"simple\"}}," +
            "\"fields\":[{\"name\":\"OBJECTID\",\"type\":\"esriFieldTypeOID\"}]" +
            "}";

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/arcgis/rest/services/Inspections/FeatureServer?f=json"] = rootJson,
            ["/arcgis/rest/services/Inspections/FeatureServer/0?f=json"] = layerJson,
            ["/arcgis/rest/services/Inspections/FeatureServer/0/query?where=1%3D1&returnCountOnly=true&f=json"] = "{\"count\":1}"
        };
    }

    private static GeoservicesImportService CreateService(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler);
        var restClient = new GeoServicesRestClient(
            httpClient,
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var connectionProvider = new Mock<IAdoNetDatabaseConnectionProvider>(MockBehavior.Loose);
        var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Loose);
        crsRegistry.Setup(registry => registry.ResolveBySridAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((int srid, CancellationToken _) => new ValueTask<CrsDefinition?>(
                srid == 3857
                    ? new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth, false)
                    : null));

        return new GeoservicesImportService(
            restClient,
            connectionProvider.Object,
            crsRegistry.Object,
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance));
    }

    private sealed class FixtureHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _responses;

        public FixtureHttpHandler(Dictionary<string, string> responses)
        {
            _responses = responses;
        }

        // Ownership of the HttpResponseMessage instances returned below transfers to the HttpClient
        // pipeline that invokes this handler; they are disposed by the caller, not here
        // (cs/local-not-disposed false positive).
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            if (!_responses.TryGetValue(pathAndQuery, out var body))
            {
                return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"error\":{\"code\":404,\"message\":\"no fixture\"}}")
                });
            }

            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
