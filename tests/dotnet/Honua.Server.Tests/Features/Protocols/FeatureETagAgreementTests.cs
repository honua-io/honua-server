// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.ODataV4, TestProtocols.Wfs20, TestProtocols.Grpc, TestProtocols.FeatureServer)]
public sealed partial class FeatureETagAgreementTests(EditableLayerRoundTrip roundTrip)
    : IClassFixture<EditableLayerRoundTrip>, IDisposable
{
    private readonly HttpClient _client = roundTrip.Host.CreateAdminClient();
    private readonly PublishedEditableLayer _layer = roundTrip.Layer;
    private readonly GrpcChannel _grpcChannel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
    {
        HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, roundTrip.Host.CreateHandler()),
    });

    public void Dispose()
    {
        _grpcChannel.Dispose();
        _client.Dispose();
    }

    private string LocalTypeName => EditableLayerRoundTrip.LayerName.Replace(' ', '_');

    private string ItemsPath => $"/ogc/features/collections/{_layer.CatalogLayerId}/items";

    private string GetFeaturePath =>
        $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={_layer.ServiceName}:{LocalTypeName}";

    private static string GetFeatureByIdPath(string resourceId) =>
        $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString("urn:ogc:def:query:OGC-WFS::GetFeatureById")}&ID={Uri.EscapeDataString(resourceId)}";

    // protects=one stored feature carries one entity token on every HTTP protocol, starting with the response that created it, and a write through any of them changes it everywhere; fails_when=a protocol omits the ETag, hashes something else, or keeps the old one after a write; no_claim=the configuration generation OGC API Features appends to the token, the gRPC version token, projected attributes or output in another CRS
    [IntegrationTest]
    [Operation(Operations.Query, Operations.Update)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /odata/Layers({layerId})/Features({objectId})")]
    [Endpoint("GET /wfs")]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /rest/services/{serviceName}/FeatureServer/{layerId}/applyEdits")]
    public async Task GetFeature_SameStoredFeature_SharesOneETagThatEveryProtocolsWriteChanges()
    {
        var target = await CreateFeatureTargetAsync("created");
        var seen = new List<string> { await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid) };
        target.CreatedETag.Should().Be(seen[0], "the tag a client gets for the feature it created is the one it can edit with");

        var ogcPutTag = await SendTaggedOkAsync(HttpMethod.Put, $"{ItemsPath}/{target.FeatureId}", GeoJson("through OGC API"));
        var afterOgcPut = await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid);
        WithoutConfigurationGeneration(ogcPutTag).Should().Be(afterOgcPut);
        seen.Add(afterOgcPut);

        var odataPatchTag = await SendTaggedOkAsync(HttpMethod.Patch, target.ODataPath, Json("""{"Attributes":{"name":"through OData"}}"""));
        var afterOdataPatch = await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid);
        odataPatchTag.Should().Be(afterOdataPatch);
        seen.Add(afterOdataPatch);

        await SendOkAsync(HttpMethod.Post, "/wfs", RenameTransaction(target.WfsFid, "through WFS"));
        seen.Add(await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid));

        var numericId = long.Parse(target.FeatureId, CultureInfo.InvariantCulture);
        await UpdateViaGrpcAsync(numericId, "through gRPC");
        seen.Add(await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid));

        await UpdateViaGeoServicesAsync(numericId, "through GeoServices");
        seen.Add(await ReadSharedETagAsync(target.FeatureId, target.ODataPath, target.WfsFid));

        seen.Should().OnlyHaveUniqueItems();
    }

    // protects=WFS-T GML metadata attributes keep one ETag across OGC API Features, OData, WFS GetFeature and WFS GetFeatureById while round-tripping in GML; fails_when=reserved GML attributes diverge ETags between raw and projected readers or drop from GetFeatureById; no_claim=gRPC version token
    [IntegrationTest]
    [Operation(Operations.Query, Operations.Update)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /odata/Layers({layerId})/Features({objectId})")]
    [Endpoint("GET /wfs")]
    [Endpoint("POST /wfs")]
    public async Task GetFeature_WfsReplaceWithGmlMetadata_SharesOneETagAcrossProtocols()
    {
        var featureId = await CreateFeatureAsync("before gml replace");
        var odataPath = $"/odata/Layers({await EditableLayerRoundTrip.FindODataLayerIdAsync(_client)})/Features({featureId})";
        var wfsResourceId = await FindWfsResourceIdAsync(featureId);
        var beforeTag = await ReadSharedETagAsync(featureId, odataPath, wfsResourceId);
        const string codeSpace = "https://example.test/codespace";

        await SendOkAsync(HttpMethod.Post, "/wfs", ReplaceWithGmlMetadataTransaction(wfsResourceId, "after gml replace", codeSpace));

        var afterTag = await ReadSharedETagAsync(featureId, odataPath, wfsResourceId);
        afterTag.Should().NotBe(beforeTag);
        var gmlBody = await SendOkAsync(HttpMethod.Get, GetFeatureByIdPath(wfsResourceId));
        gmlBody.Should().Contain("<gml:description>GML description</gml:description>");
        gmlBody.Should().Contain($"<gml:identifier codeSpace=\"{codeSpace}\">ext-{featureId}</gml:identifier>");
    }

    private async Task<string> ReadSharedETagAsync(string featureId, string odataPath, string wfsResourceId)
    {
        var wfsItem = $"{GetFeaturePath}&RESOURCEID={Uri.EscapeDataString(wfsResourceId)}";
        var (odataHeaderTag, odataBodyTag) = await ReadODataETagsAsync(odataPath);
        var tags = new Dictionary<string, string?>
        {
            ["OGC API Features GeoJSON"] = WithoutConfigurationGeneration(await ReadETagAsync($"{ItemsPath}/{featureId}")),
            ["OGC API Features GML"] = WithoutConfigurationGeneration(await ReadETagAsync($"{ItemsPath}/{featureId}?f=gml")),
            ["OGC API Features CSV"] = WithoutConfigurationGeneration(await ReadETagAsync($"{ItemsPath}/{featureId}?f=csv")),
            ["OData header"] = odataHeaderTag,
            ["OData @odata.etag"] = odataBodyTag,
            ["WFS GML"] = await ReadETagAsync(wfsItem),
            ["WFS GML by filter"] = await ReadETagAsync($"{GetFeaturePath}&FILTER={Uri.EscapeDataString(ResourceIdFilter(wfsResourceId))}"),
            ["WFS GeoJSON"] = await ReadETagAsync($"{wfsItem}&OUTPUTFORMAT=application/json"),
            ["WFS GetFeatureById"] = await ReadETagAsync(GetFeatureByIdPath(wfsResourceId)),
        };
        tags.Values.Should().NotContainNulls(Describe(tags));
        tags.Values.Distinct().Should().ContainSingle(Describe(tags));
        return tags["OData header"]!;
    }

    // protects=reading one feature for its ETag returns the GeoJSON a page of the same features returns; fails_when=coordinates, rounding, id or properties differ between the two reads; no_claim=output in another CRS
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_OneFeatureAsGeoJson_MatchesTheSameFeatureInAPage()
    {
        var featureId = await CreateFeatureAsync("precise");
        var resourceId = await FindWfsResourceIdAsync(featureId);

        var single = await ReadGeoJsonFeaturesAsync($"&RESOURCEID={Uri.EscapeDataString(resourceId)}");
        var page = await ReadGeoJsonFeaturesAsync(string.Empty);

        var alone = single.Should().ContainSingle().Subject!;
        var inPage = page.Single(feature => feature!["id"]!.ToString() == resourceId)!;
        alone.ToJsonString().Should().Be(inPage.ToJsonString());
    }

    // protects=reading one feature for its ETag returns the GML a page of the same features returns; fails_when=coordinates, axis order, CRS name, ids or properties differ between the two reads; no_claim=geometries other than points, which the next test covers, or digits past the fifteenth decimal, which a page rounds
    [IntegrationTheory]
    [InlineData("")]
    [InlineData("&SRSNAME=urn:ogc:def:crs:OGC:1.3:CRS84")]
    [InlineData("&SRSNAME=http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_OneFeatureAsGml_MatchesTheSameFeatureInAPage(string srsName)
    {
        var resourceId = await FindWfsResourceIdAsync(await CreateFeatureAsync("precise"));

        var single = await ReadGmlFeaturesAsync($"&RESOURCEID={Uri.EscapeDataString(resourceId)}{srsName}");
        var page = await ReadGmlFeaturesAsync(srsName);

        single.Should().ContainSingle();
        single[resourceId].Should().Be(page[resourceId]);
    }

    // protects=a feature read alone has the same GML geometry as in a page, whatever its geometry type; fails_when=element names, nesting, line or ring direction, ids or heights differ between the two reads; no_claim=curves with arcs
    [IntegrationTheory]
    [InlineData("LINESTRING(0 0, 1 2, 3 4)")]
    [InlineData("LINESTRING Z (0 0 5, 1 2 6)")]
    [InlineData("MULTIPOINT((0 0), (1 2))")]
    [InlineData("MULTILINESTRING((0 0, 1 2), (3 4, 5 6))")]
    [InlineData("POLYGON((0 0, 0 9, 9 9, 9 0, 0 0), (2 2, 4 2, 4 4, 2 4, 2 2))")]
    [InlineData("MULTIPOLYGON(((0 0, 0 9, 9 9, 9 0, 0 0)), ((20 20, 20 21, 21 21, 20 20)))")]
    [InlineData("GEOMETRYCOLLECTION(POINT(0 0), LINESTRING(1 2, 3 4))")]
    [InlineData("GEOMETRYCOLLECTION(LINESTRING(1 2, 3 4), POLYGON((0 0, 0 9, 9 9, 0 0)))")]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_OneStoredGeometryAsGml_MatchesTheSameFeatureInAPage(string wkt)
    {
        var featureId = await CreateFeatureAsync("shaped");
        await StoreGeometryAsync(featureId, wkt);
        var resourceId = await FindWfsResourceIdAsync(featureId);

        var single = await ReadGmlFeaturesAsync($"&RESOURCEID={Uri.EscapeDataString(resourceId)}");
        var page = await ReadGmlFeaturesAsync(string.Empty);

        single[resourceId].Should().Be(page[resourceId]);
    }

    private async Task StoreGeometryAsync(string featureId, string wkt)
    {
        await using var connection = await roundTrip.Host.Postgres.GetConnectionAsync(roundTrip.Host.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE features SET geometry = ST_GeomFromText(@wkt, 4326) WHERE layer_id = @layerId AND objectid = @objectId";
        command.Parameters.AddWithValue("wkt", wkt);
        command.Parameters.AddWithValue("layerId", _layer.CatalogLayerId);
        command.Parameters.AddWithValue("objectId", long.Parse(featureId, CultureInfo.InvariantCulture));
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task<Dictionary<string, string>> ReadGmlFeaturesAsync(string query)
    {
        XNamespace gml = "http://www.opengis.net/gml/3.2";
        XNamespace wfs = "http://www.opengis.net/wfs/2.0";
        return XDocument.Parse(await SendOkAsync(HttpMethod.Get, GetFeaturePath + query))
            .Descendants(wfs + "member")
            .Select(static member => member.Elements().Single())
            .ToDictionary(feature => feature.Attribute(gml + "id")!.Value, static feature => WithoutOptionalMarkup(feature).ToString());
    }

    // The database states the default of two dimensions and declares no namespace twice; the server's own writer
    // does the reverse. Neither changes what the document says.
    private static XElement WithoutOptionalMarkup(XElement feature)
    {
        feature.DescendantsAndSelf().Attributes()
            .Where(static attribute => attribute.IsNamespaceDeclaration || attribute is { Name.LocalName: "srsDimension", Value: "2" })
            .Remove();
        return feature;
    }

    private static string ResourceIdFilter(string resourceId)
        => $"""<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0"><fes:ResourceId rid="{resourceId}"/></fes:Filter>""";

    // OGC API Features also changes its ETag when the configuration changes and accepts either form in If-Match.
    private static string? WithoutConfigurationGeneration(string? etag)
        => etag is null ? null : ConfigurationGeneration().Replace(etag, "\"");

    [GeneratedRegex("-g[0-9]+\"$")]
    private static partial Regex ConfigurationGeneration();

    private static string Describe(Dictionary<string, string?> tags)
        => string.Join("; ", tags.Select(static tag => $"{tag.Key}: {tag.Value ?? "none"}"));

    private async Task<string> CreateFeatureAsync(string name) => (await CreateTaggedFeatureAsync(name)).FeatureId;

    private async Task<(string FeatureId, string? ETag)> CreateTaggedFeatureAsync(string name)
    {
        using var response = await _client.PostAsync(ItemsPath, GeoJson(name));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return (JsonNode.Parse(body)!["id"]!.ToString(), WithoutConfigurationGeneration(response.Headers.ETag?.ToString()));
    }

    private async Task<string> FindWfsResourceIdAsync(string featureId)
        => (await ReadGeoJsonFeaturesAsync(string.Empty))
            .Select(static feature => feature!["id"]!.ToString())
            .Single(id => id.EndsWith($".{featureId}", StringComparison.Ordinal));

    private async Task<JsonArray> ReadGeoJsonFeaturesAsync(string query)
        => JsonNode.Parse(await SendOkAsync(HttpMethod.Get, $"{GetFeaturePath}&OUTPUTFORMAT=application/json{query}"))!["features"]!.AsArray();

    private async Task<string?> ReadETagAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return response.Headers.ETag?.ToString();
    }

    private async Task<string> SendOkAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {path} answered {(int)response.StatusCode}: {body}");
        return body;
    }

    private static StringContent GeoJson(string name) => new(
        $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[-157.81234567891234,21.31]},"properties":{"name":"{{{name}}}"}}""",
        Encoding.UTF8,
        "application/geo+json");

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private StringContent RenameTransaction(string resourceId, string name) => new(
        $"""
        <wfs:Transaction service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
            xmlns:rt="http://honua.io/wfs/{_layer.ServiceName}">
          <wfs:Update typeName="rt:{LocalTypeName}">
            <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>{name}</wfs:Value></wfs:Property>
            <fes:Filter><fes:ResourceId rid="{resourceId}" /></fes:Filter>
          </wfs:Update>
        </wfs:Transaction>
        """,
        Encoding.UTF8,
        "application/xml");

    private StringContent ReplaceWithGmlMetadataTransaction(string resourceId, string name, string codeSpace)
    {
        var objectId = resourceId[(resourceId.LastIndexOf('.') + 1)..];
        return new(
            $"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:rt="http://honua.io/wfs/{_layer.ServiceName}">
              <wfs:Replace>
                <rt:{LocalTypeName} gml:id="{resourceId}">
                  <gml:description>GML description</gml:description>
                  <gml:identifier codeSpace="{codeSpace}">ext-{objectId}</gml:identifier>
                  <gml:name>{name}</gml:name>
                  <rt:name>{name}</rt:name>
                  <rt:geom><gml:Point srsName="urn:ogc:def:crs:OGC:1.3:CRS84"><gml:pos>-157.81234567891234 21.31</gml:pos></gml:Point></rt:geom>
                </rt:{LocalTypeName}>
                <fes:Filter><fes:ResourceId rid="{resourceId}" /></fes:Filter>
              </wfs:Replace>
            </wfs:Transaction>
            """,
            Encoding.UTF8,
            "application/xml");
    }
}
