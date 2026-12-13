// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

// A position in the layer's own CRS, EPSG:26910 (metres); Z is the height every write must keep.
public sealed record UtmPosition(double Easting, double Northing, double? Height)
{
    public string Text => Height is { } height
        ? string.Create(CultureInfo.InvariantCulture, $"{Easting} {Northing} {height}")
        : string.Create(CultureInfo.InvariantCulture, $"{Easting} {Northing}");

    public string GeoJsonCoordinates => $"[{Text.Replace(' ', ',')}]";
}

public sealed record ParityWriteResult(string Request, bool Accepted, long? ObjectId, string Body);

public interface IParityWriteSurface
{
    string Name { get; }

    Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, UtmPosition position);

    Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, long objectId, UtmPosition position);
}

// One 3D edit, every write protocol, on the editable copy of the elevated EPSG:26910 parity layer: a
// geometry with Z is stored with its Z, and a geometry without Z is refused, the same on every protocol.
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.FeatureServer, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class ProtocolWriteParityTests(ProtocolParityFixture fixture)
{
    private static readonly UtmPosition Created = new(543210.5, 4195432.25, 24.5);
    private static readonly UtmPosition Moved = new(543300.75, 4195500.5, 2377.25);
    private static readonly UtmPosition Flat = new(543250, 4195450, null);

    public static readonly IReadOnlyList<IParityWriteSurface> Surfaces =
    [
        new OgcFeaturesWriteSurface(),
        new ODataWriteSurface(),
        new WfsTransactionWriteSurface(),
        new GeoServicesWriteSurface(),
        new GrpcWriteSurface(),
    ];

    public static TheoryData<string> SurfaceNames => [.. Surfaces.Select(static surface => surface.Name)];

    [IntegrationTheory]
    [MemberData(nameof(SurfaceNames))]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task Write_GeometryWithZOnEveryProtocol_IsStoredWithItsZ(string surface)
    {
        var writer = Surfaces.Single(candidate => candidate.Name == surface);
        var layer = fixture.EditableElevated;

        var created = await writer.CreateAsync(fixture, layer, Created);
        AssertAccepted(surface, created);
        (await ReadStoredAsync(layer, created.ObjectId!.Value)).Should().Be(Created, "{0} create keeps Z", surface);

        var moved = await writer.MoveAsync(fixture, layer, created.ObjectId.Value, Moved);
        AssertAccepted(surface, moved);
        (await ReadStoredAsync(layer, created.ObjectId.Value)).Should().Be(Moved, "{0} geometry update keeps Z", surface);
    }

    [IntegrationTheory]
    [MemberData(nameof(SurfaceNames))]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task Write_GeometryWithoutZOnEveryProtocol_IsRefusedNamingZ(string surface)
    {
        var writer = Surfaces.Single(candidate => candidate.Name == surface);
        var layer = fixture.EditableElevated;
        var created = await writer.CreateAsync(fixture, layer, Created);
        AssertAccepted(surface, created);

        var flatCreate = await writer.CreateAsync(fixture, layer, Flat);
        var flatMove = await writer.MoveAsync(fixture, layer, created.ObjectId!.Value, Flat);

        AssertRefusedNamingZ(surface, flatCreate);
        AssertRefusedNamingZ(surface, flatMove);
        (await ReadStoredAsync(layer, created.ObjectId.Value)).Should().Be(Created, "{0} refused update leaves the stored geometry", surface);
    }

    private static void AssertRefusedNamingZ(string surface, ParityWriteResult result)
    {
        using (new AssertionScope($"{surface} {result.Request} answered: {result.Body}"))
        {
            result.Accepted.Should().BeFalse("a 2D geometry would erase the layer's heights");
            result.Body.Should().Contain("must include z");
        }
    }

    private static void AssertAccepted(string surface, ParityWriteResult result)
    {
        using (new AssertionScope($"{surface} {result.Request} answered: {result.Body}"))
        {
            result.Accepted.Should().BeTrue();
            result.ObjectId.Should().NotBeNull();
        }
    }

    private async Task<UtmPosition> ReadStoredAsync(PublishedParityLayer layer, long objectId)
    {
        var query = string.Create(CultureInfo.InvariantCulture,
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/query?objectIds={objectId}&returnGeometry=true&returnZ=true&outSR=26910&f=json");
        using var response = await fixture.Client.GetAsync(query);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var geometry = document.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle(body).Subject.GetProperty("geometry");
        return new(
            Math.Round(geometry.GetProperty("x").GetDouble(), 2),
            Math.Round(geometry.GetProperty("y").GetDouble(), 2),
            geometry.TryGetProperty("z", out var z) && z.ValueKind == JsonValueKind.Number ? z.GetDouble() : null);
    }
}

public sealed class OgcFeaturesWriteSurface : IParityWriteSurface
{
    private const string Utm10 = "<http://www.opengis.net/def/crs/EPSG/0/26910>";

    public string Name => "ogc-features";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, UtmPosition position)
    {
        var request = $"/ogc/features/collections/{layer.StorageLayerId}/items";
        var response = await SendAsync(fixture, HttpMethod.Post, request, position);
        if (response.Status != (int)HttpStatusCode.Created)
        {
            return new(request, false, null, response.Body);
        }

        using var feature = JsonDocument.Parse(response.Body);
        return new(request, true, ParityNormalizer.ParseFeatureId(feature.RootElement.GetProperty("id")), response.Body);
    }

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, long objectId, UtmPosition position)
    {
        var request = string.Create(CultureInfo.InvariantCulture, $"/ogc/features/collections/{layer.StorageLayerId}/items/{objectId}");
        var response = await SendAsync(fixture, HttpMethod.Put, request, position);
        return new(request, response.Status == (int)HttpStatusCode.OK, objectId, response.Body);
    }

    private static Task<ParityHttpResponse> SendAsync(ProtocolParityFixture fixture, HttpMethod method, string request, UtmPosition position)
    {
        var content = new StringContent(
            """{"type":"Feature","geometry":{"type":"Point","coordinates":""" + position.GeoJsonCoordinates + """},"properties":{"name":"ogc"}}""",
            Encoding.UTF8,
            "application/geo+json");
        content.Headers.Add("Content-Crs", Utm10);
        return ParityHttp.SendAsync(fixture.Client, new ParityRequest(method, request) { Content = content });
    }
}

public sealed class ODataWriteSurface : IParityWriteSurface
{
    public string Name => "odata";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, UtmPosition position)
    {
        var request = $"/odata/Layers({layer.StorageLayerId})/Features";
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Post, request) { Content = Body(position) });
        if (response.Status != (int)HttpStatusCode.Created)
        {
            return new(request, false, null, response.Body);
        }

        using var feature = JsonDocument.Parse(response.Body);
        return new(request, true, feature.RootElement.GetProperty("ObjectId").GetInt64(), response.Body);
    }

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, long objectId, UtmPosition position)
    {
        var request = string.Create(CultureInfo.InvariantCulture, $"/odata/Features({layer.StorageLayerId},{objectId})");
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Patch, request) { Content = Body(position) });
        return new(request, response.Status == (int)HttpStatusCode.OK, objectId, response.Body);
    }

    private static StringContent Body(UtmPosition position) => new(
        """{"Geometry":{"type":"Point","coordinates":""" + position.GeoJsonCoordinates + """},"Attributes":{"name":"odata"}}""",
        Encoding.UTF8,
        "application/json");
}

public sealed class WfsTransactionWriteSurface : IParityWriteSurface
{
    private const string Utm10 = "urn:ogc:def:crs:EPSG::26910";

    public string Name => "wfs-t";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, UtmPosition position)
    {
        var type = await FeatureTypeAsync(fixture, layer);
        var response = await TransactAsync(fixture, type, $$"""
            <wfs:Insert><pt:{{type.LocalName}}>
              <pt:name>wfs</pt:name>
              <pt:{{type.GeometryProperty}}>{{Point(position)}}</pt:{{type.GeometryProperty}}>
            </pt:{{type.LocalName}}></wfs:Insert>
            """);
        var resourceId = Regex.Match(response.Body, "rid=\"(?<rid>[^\"]+)\"", RegexOptions.CultureInvariant).Groups["rid"].Value;
        var accepted = response.Status == (int)HttpStatusCode.OK && resourceId.Length > 0;
        long? objectId = accepted
            ? long.Parse(resourceId[(resourceId.LastIndexOf('.') + 1)..], CultureInfo.InvariantCulture)
            : null;
        return new("POST /wfs Insert", accepted, objectId, response.Body);
    }

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, long objectId, UtmPosition position)
    {
        var type = await FeatureTypeAsync(fixture, layer);
        var resourceId = string.Create(CultureInfo.InvariantCulture, $"{layer.WfsTypeName.Replace(':', '.')}.{objectId}");
        var response = await TransactAsync(fixture, type, $$"""
            <wfs:Update typeName="pt:{{type.LocalName}}">
              <wfs:Property><wfs:ValueReference>{{type.GeometryProperty}}</wfs:ValueReference><wfs:Value>{{Point(position)}}</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="{{resourceId}}" /></fes:Filter>
            </wfs:Update>
            """);
        var accepted = response.Status == (int)HttpStatusCode.OK && response.Body.Contains("<wfs:totalUpdated>1</wfs:totalUpdated>", StringComparison.Ordinal);
        return new("POST /wfs Update", accepted, objectId, response.Body);
    }

    private static string Point(UtmPosition position)
        => $"""<gml:Point srsName="{Utm10}" srsDimension="{(position.Height is null ? 2 : 3)}"><gml:pos>{position.Text}</gml:pos></gml:Point>""";

    private sealed record FeatureType(string Namespace, string LocalName, string GeometryProperty);

    private static async Task<FeatureType> FeatureTypeAsync(ProtocolParityFixture fixture, PublishedParityLayer layer)
    {
        var schema = XDocument.Parse(await fixture.Client.GetStringAsync(
            $"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={ParityHttp.Escape(layer.WfsTypeName)}"));
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        var geometryProperty = schema.Descendants(xsd + "element")
            .Single(element => ((string?)element.Attribute("type"))?.StartsWith("gml:", StringComparison.Ordinal) == true)
            .Attribute("name")!.Value;
        return new(schema.Root!.Attribute("targetNamespace")!.Value, layer.WfsTypeName[(layer.WfsTypeName.IndexOf(':') + 1)..], geometryProperty);
    }

    private static Task<ParityHttpResponse> TransactAsync(ProtocolParityFixture fixture, FeatureType type, string action)
    {
        var transaction = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:pt="{{type.Namespace}}">{{action}}</wfs:Transaction>
            """;
        return ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Post, "/wfs")
        {
            Content = new StringContent(transaction, Encoding.UTF8, "application/xml"),
        });
    }
}

public sealed class GeoServicesWriteSurface : IParityWriteSurface
{
    public string Name => "geoservices";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, UtmPosition position)
        => await ApplyEditsAsync(fixture, layer, "adds", "addResults", Feature(position, new JsonObject { ["name"] = "geoservices" }));

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, long objectId, UtmPosition position)
    {
        using var layerInfo = JsonDocument.Parse(await fixture.Client.GetStringAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}?f=json"));
        var objectIdField = layerInfo.RootElement.GetProperty("objectIdField").GetString()!;
        return await ApplyEditsAsync(fixture, layer, "updates", "updateResults", Feature(position, new JsonObject { [objectIdField] = objectId }));
    }

    private static JsonObject Feature(UtmPosition position, JsonObject attributes)
    {
        var geometry = new JsonObject
        {
            ["x"] = position.Easting,
            ["y"] = position.Northing,
            ["spatialReference"] = new JsonObject { ["wkid"] = 26910 },
        };
        if (position.Height is { } height)
        {
            geometry["z"] = height;
        }

        return new JsonObject { ["geometry"] = geometry, ["attributes"] = attributes };
    }

    private static async Task<ParityWriteResult> ApplyEditsAsync(
        ProtocolParityFixture fixture, PublishedParityLayer layer, string edit, string results, JsonObject feature)
    {
        var request = $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits";
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Post, request)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["rollbackOnFailure"] = "true",
                [edit] = new JsonArray(feature).ToJsonString(),
            }),
        });
        using var document = JsonDocument.Parse(response.Body);
        var result = document.RootElement.TryGetProperty(results, out var editResults) && editResults.GetArrayLength() == 1
            ? editResults[0]
            : default;
        var accepted = result.ValueKind == JsonValueKind.Object && result.GetProperty("success").GetBoolean();
        return new(request, accepted, accepted ? result.GetProperty("objectId").GetInt64() : null, response.Body);
    }
}

public sealed class GrpcWriteSurface : IParityWriteSurface
{
    public string Name => "grpc";

    public Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, UtmPosition position)
        => ApplyEditsAsync(fixture, layer, new Proto.Feature
        {
            Geometry = Point(position),
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "grpc" } },
        });

    public Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, long objectId, UtmPosition position)
        => ApplyEditsAsync(fixture, layer, new Proto.Feature { Id = objectId, Geometry = Point(position) });

    private static Proto.Geometry Point(UtmPosition position)
    {
        var point = new Proto.PointGeometry { X = position.Easting, Y = position.Northing };
        if (position.Height is { } height)
        {
            point.Z = height;
        }

        return new Proto.Geometry { Point = point };
    }

    private static async Task<ParityWriteResult> ApplyEditsAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, Proto.Feature feature)
    {
        using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.Host.CreateHandler()),
        });
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var request = new Proto.ApplyEditsRequest { ServiceId = layer.ServiceName, LayerId = layer.ServiceLayerIndex, RollbackOnFailure = true };
        (feature.Id == 0 ? request.Adds : request.Updates).Add(feature);
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (fixture.Host.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", fixture.Host.CurrentSchema);
        }

        try
        {
            var response = await client.ApplyEditsAsync(request, headers);
            var result = response.AddResults.Concat(response.UpdateResults).Single();
            return new(request.ToString(), result.Success, result.Success ? result.ObjectId : null, response.ToString());
        }
        catch (RpcException exception)
        {
            return new(request.ToString(), false, null, exception.Status.Detail);
        }
    }
}
