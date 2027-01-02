// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerRc3ParityIntegrationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task ServiceMetadata_ReportsSpatialReferenceUnits()
    {
        using var response = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer?f=json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("units").GetString().Should().Be("esriDecimalDegrees");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_LayerDefsOutFieldsAndReturnIdsOnlyPagination_HonorsRequestedFieldsAndPage()
    {
        var rawLayerDefs = $$"""[{"layerId":{{WebAppFixture.TestLayerId}},"where":"1=1","outFields":"name"}]""";
        var layerDefs = Uri.EscapeDataString(rawLayerDefs);
        using var fieldsResp = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&f=json&layerDefs={layerDefs}");
        var fieldsBody = await fieldsResp.Content.ReadAsStringAsync();
        fieldsResp.StatusCode.Should().Be(HttpStatusCode.OK, fieldsBody);

        using var fieldsDoc = JsonDocument.Parse(fieldsBody);
        fieldsDoc.RootElement.TryGetProperty("layers", out var layersElement).Should().BeTrue(fieldsBody);

        var layer0 = layersElement[0];
        var fieldNames = layer0.GetProperty("fields").EnumerateArray()
            .Select(static f => f.GetProperty("name").GetString()!)
            .ToArray();
        fieldNames.Should().Contain("name").And.OnlyContain(static n =>
            n.Equals("name", StringComparison.OrdinalIgnoreCase) ||
            n.Equals("objectid", StringComparison.OrdinalIgnoreCase) ||
            n.Equals("fid", StringComparison.OrdinalIgnoreCase));

        using var allIdsResp = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&returnIdsOnly=true&f=json&layers={WebAppFixture.TestLayerId}");
        using var allIdsDoc = JsonDocument.Parse(await allIdsResp.Content.ReadAsStringAsync());
        var allIds = allIdsDoc.RootElement.GetProperty("layers")[0].GetProperty("objectIds")
            .EnumerateArray().Select(static e => e.GetInt64()).ToArray();
        allIds.Length.Should().BeGreaterThanOrEqualTo(2);

        using var pagedIdsResp = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query?where=1=1&returnIdsOnly=true&resultOffset=1&resultRecordCount=1&f=json&layers={WebAppFixture.TestLayerId}");
        using var pagedIdsDoc = JsonDocument.Parse(await pagedIdsResp.Content.ReadAsStringAsync());
        var pagedIds = pagedIdsDoc.RootElement.GetProperty("layers")[0].GetProperty("objectIds")
            .EnumerateArray().Select(static e => e.GetInt64()).ToArray();
        pagedIds.Should().Equal(allIds[1]);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task LayerQuery_ReturnIdsOnlyPbfWithOffsetAndCount_HonorsPagination()
    {
        using var allResp = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1=1&returnIdsOnly=true&f=json");
        using var allDoc = JsonDocument.Parse(await allResp.Content.ReadAsStringAsync());
        var allIds = allDoc.RootElement.GetProperty("objectIds").EnumerateArray()
            .Select(static e => e.GetInt64()).ToArray();
        allIds.Length.Should().BeGreaterThanOrEqualTo(2);

        using var pbfResp = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1=1&returnIdsOnly=true&resultOffset=1&resultRecordCount=1&f=pbf");
        pbfResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var pbfBytes = await pbfResp.Content.ReadAsByteArrayAsync();
        var pagedDecoded = FeatureCollectionPBufferAssertions.Decode(pbfBytes);
        pagedDecoded.QueryResult.IdsResult.Should().NotBeNull();
        pagedDecoded.QueryResult.IdsResult!.ObjectIds.Should().Equal(allIds[1]);

        using var fullPbfResp = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1=1&returnIdsOnly=true&f=pbf");
        fullPbfResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var fullPbfBytes = await fullPbfResp.Content.ReadAsByteArrayAsync();
        var fullDecoded = FeatureCollectionPBufferAssertions.Decode(fullPbfBytes);
        fullDecoded.QueryResult.IdsResult.Should().NotBeNull();
        fullDecoded.QueryResult.IdsResult!.ObjectIds.Should().Equal(allIds);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/queryDomains")]
    public async Task LayerMetadata_ReturnDomainNamesAndQueryDomainsSubtypeOnly_ReturnExpectedDomains()
    {
        var snapshot = fixture.GetCurrentV2GraphSnapshot();
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(BuildGraphWithSubtypeOnlyDomain(snapshot), schema: fixture.CurrentSchema);

        try
        {
            using var metaResp = await fixture.Client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}?f=json&returnDomainNames=true");
            var metaBody = await metaResp.Content.ReadAsStringAsync();
            metaResp.StatusCode.Should().Be(HttpStatusCode.OK, metaBody);
            using var metaDoc = JsonDocument.Parse(metaBody);
            var nameField = metaDoc.RootElement.GetProperty("fields").EnumerateArray()
                .First(static f => f.GetProperty("name").GetString()!.Equals("name", StringComparison.OrdinalIgnoreCase));
            var domainJson = nameField.GetProperty("domain");
            domainJson.GetProperty("name").GetString().Should().Be("primary_field_domain");
            domainJson.TryGetProperty("codedValues", out _).Should().BeFalse();

            using var domainsResp = await fixture.Client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/queryDomains?layers=[{WebAppFixture.TestLayerId}]&f=json");
            var domainsBody = await domainsResp.Content.ReadAsStringAsync();
            domainsResp.StatusCode.Should().Be(HttpStatusCode.OK, domainsBody);
            using var domainsDoc = JsonDocument.Parse(domainsBody);
            var domainNames = domainsDoc.RootElement.GetProperty("domains").EnumerateArray()
                .Select(static d => d.GetProperty("name").GetString()!)
                .ToArray();
            domainNames.Should().Contain("primary_field_domain").And.Contain("subtype_only_domain");
        }
        finally
        {
            provider.SetGraph(snapshot.Graph with { Revision = snapshot.Graph.Revision + 2 }, schema: fixture.CurrentSchema);
        }
    }

    private static MetadataV2Graph BuildGraphWithSubtypeOnlyDomain(MetadataV2GraphSnapshot snapshot)
    {
        var targetResource = snapshot.Graph.Resources.First(r =>
            snapshot.Graph.Publications.Any(p => p.ResourceId == r.Metadata.Id && p.LayerIndex == WebAppFixture.TestLayerId));
        var fieldDomain = CreateCodedDomain("primary_field_domain", "A", "Alpha");
        var subtypeOnlyDomain = CreateCodedDomain("subtype_only_domain", "S", "Special");
        var updatedFields = targetResource.SchemaFields.Select(f =>
            f.Name.Equals("name", StringComparison.OrdinalIgnoreCase) ? f with { Domain = fieldDomain } : f).ToArray();
        var updatedResource = targetResource with
        {
            SchemaFields = updatedFields,
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "name",
                Subtypes =
                [
                    new MetadataV2Subtype
                    {
                        Code = JsonSerializer.SerializeToElement(1),
                        Name = "Primary",
                        FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["name"] = new() { Domain = subtypeOnlyDomain }
                        }
                    }
                ]
            }
        };
        var updatedResources = snapshot.Graph.Resources.Select(r =>
            r.Metadata.Id == targetResource.Metadata.Id ? updatedResource : r).ToArray();
        return snapshot.Graph with { Revision = snapshot.Graph.Revision + 1, Resources = updatedResources };
    }

    private static MetadataV2FieldDomain CreateCodedDomain(string name, string code, string label)
        => new()
        {
            Type = "codedValue",
            Name = name,
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(code), Name = label }]
        };

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ServiceQuery_WithTimeAndGeometryWhenLayerIsNonTemporal_StillSucceeds()
    {
        var geometry = Uri.EscapeDataString("""{"xmin":-180,"ymin":-90,"xmax":180,"ymax":90}""");
        using var response = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/query"
            + $"?where=1=1&geometry={geometry}&geometryType=esriGeometryEnvelope&inSR=4326&time=1577836800000,1893456000000&f=json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        doc.RootElement.GetProperty("layers").GetArrayLength().Should().BeGreaterThan(0);
    }
}
