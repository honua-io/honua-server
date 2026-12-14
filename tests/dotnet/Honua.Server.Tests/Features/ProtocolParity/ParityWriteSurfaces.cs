// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

// A write's answer: the stored feature's object id, or none when the protocol refused it.
public sealed record ParityWriteResult
{
    public required string Request { get; init; }

    public required string Body { get; init; }

    public long? ObjectId { get; init; }

    public bool Accepted => ObjectId is not null;

    public static ParityWriteResult Stored(string request, long objectId, string body) => new() { Request = request, ObjectId = objectId, Body = body };

    public static ParityWriteResult Refused(string request, string body) => new() { Request = request, Body = body };
}

public sealed record ParityMove(long ObjectId, ParityPosition To);

public sealed record ParityWrite(long ObjectId, string Name, ParityPosition Position);

public interface IParityWriteSurface
{
    string Name { get; }

    Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityPosition position);

    Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityMove move);
}

public sealed class OgcFeaturesWriteSurface : IParityWriteSurface
{
    public string Name => "ogc-features";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityPosition position)
    {
        var request = $"/ogc/features/collections/{layer.StorageLayerId}/items";
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Post, request) { Content = Content(layer, position) });
        if (response.Status != (int)HttpStatusCode.Created)
        {
            return ParityWriteResult.Refused(request, response.Body);
        }

        using var feature = JsonDocument.Parse(response.Body);
        return ParityNormalizer.ParseFeatureId(feature.RootElement.GetProperty("id")) is { } objectId
            ? ParityWriteResult.Stored(request, objectId, response.Body)
            : ParityWriteResult.Refused(request, response.Body);
    }

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityMove move)
    {
        var request = string.Create(CultureInfo.InvariantCulture, $"/ogc/features/collections/{layer.StorageLayerId}/items/{move.ObjectId}");
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Put, request) { Content = Content(layer, move.To) });
        return response.Status == (int)HttpStatusCode.OK
            ? ParityWriteResult.Stored(request, move.ObjectId, response.Body)
            : ParityWriteResult.Refused(request, response.Body);
    }

    private StringContent Content(PublishedParityLayer layer, ParityPosition position)
    {
        var content = new StringContent(
            """{"type":"Feature","geometry":{"type":"Point","coordinates":""" + position.GeoJsonCoordinates + """},"properties":{"name":""" + "\"" + Name + "\"" + """}}""",
            Encoding.UTF8,
            "application/geo+json");
        content.Headers.Add("Content-Crs", layer.Layer.StorageSrid == ParityNormalizer.Wgs84
            ? "<http://www.opengis.net/def/crs/OGC/1.3/CRS84>"
            : $"<http://www.opengis.net/def/crs/EPSG/0/{layer.Layer.StorageSrid}>");
        return content;
    }
}

public sealed class ODataWriteSurface : IParityWriteSurface
{
    public string Name => "odata";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityPosition position)
    {
        var request = $"/odata/Layers({layer.StorageLayerId})/Features";
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Post, request) { Content = Body(position) });
        if (response.Status != (int)HttpStatusCode.Created)
        {
            return ParityWriteResult.Refused(request, response.Body);
        }

        using var feature = JsonDocument.Parse(response.Body);
        return ParityWriteResult.Stored(request, feature.RootElement.GetProperty("ObjectId").GetInt64(), response.Body);
    }

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityMove move)
    {
        var request = string.Create(CultureInfo.InvariantCulture, $"/odata/Features({layer.StorageLayerId},{move.ObjectId})");
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Patch, request) { Content = Body(move.To) });
        return response.Status == (int)HttpStatusCode.OK
            ? ParityWriteResult.Stored(request, move.ObjectId, response.Body)
            : ParityWriteResult.Refused(request, response.Body);
    }

    private StringContent Body(ParityPosition position) => new(
        """{"Geometry":{"type":"Point","coordinates":""" + position.GeoJsonCoordinates + """},"Attributes":{"name":""" + "\"" + Name + "\"" + """}}""",
        Encoding.UTF8,
        "application/json");
}

public sealed class WfsTransactionWriteSurface : IParityWriteSurface
{
    public string Name => "wfs-t";

    public async Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityPosition position)
    {
        var type = await FeatureTypeAsync(fixture, layer);
        var response = await TransactAsync(fixture, type, $$"""
            <wfs:Insert><pt:{{type.LocalName}}>
              <pt:name>{{Name}}</pt:name>
              <pt:{{type.GeometryProperty}}>{{Point(layer, position)}}</pt:{{type.GeometryProperty}}>
            </pt:{{type.LocalName}}></wfs:Insert>
            """);
        var resourceId = Regex.Match(response.Body, "rid=\"(?<rid>[^\"]+)\"", RegexOptions.CultureInvariant).Groups["rid"].Value;
        const string Request = "POST /wfs Insert";
        return response.Status == (int)HttpStatusCode.OK && resourceId.Length > 0
            ? ParityWriteResult.Stored(Request, long.Parse(resourceId[(resourceId.LastIndexOf('.') + 1)..], CultureInfo.InvariantCulture), response.Body)
            : ParityWriteResult.Refused(Request, response.Body);
    }

    public async Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityMove move)
    {
        var type = await FeatureTypeAsync(fixture, layer);
        var resourceId = string.Create(CultureInfo.InvariantCulture, $"{layer.WfsTypeName.Replace(':', '.')}.{move.ObjectId}");
        var response = await TransactAsync(fixture, type, $$"""
            <wfs:Update typeName="pt:{{type.LocalName}}">
              <wfs:Property><wfs:ValueReference>{{type.GeometryProperty}}</wfs:ValueReference><wfs:Value>{{Point(layer, move.To)}}</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="{{resourceId}}" /></fes:Filter>
            </wfs:Update>
            """);
        const string Request = "POST /wfs Update";
        return response.Status == (int)HttpStatusCode.OK && response.Body.Contains("<wfs:totalUpdated>1</wfs:totalUpdated>", StringComparison.Ordinal)
            ? ParityWriteResult.Stored(Request, move.ObjectId, response.Body)
            : ParityWriteResult.Refused(Request, response.Body);
    }

    private static string Point(PublishedParityLayer layer, ParityPosition position)
    {
        var srid = layer.Layer.StorageSrid;
        var text = srid == ParityNormalizer.Wgs84 ? position.NorthingFirstText : position.Text;
        return $"""<gml:Point srsName="urn:ogc:def:crs:EPSG::{srid}" srsDimension="{(position.Z is null ? 2 : 3)}"><gml:pos>{text}</gml:pos></gml:Point>""";
    }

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

    public Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityPosition position)
        => ApplyEditsAsync(fixture, layer, GeoServicesEdit.Add(Feature(layer, position, new JsonObject { ["name"] = Name })));

    public Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityMove move)
        => ApplyEditsAsync(fixture, layer, GeoServicesEdit.Update(Feature(layer, move.To, new JsonObject { [layer.IdField] = move.ObjectId })));

    private sealed record GeoServicesEdit(string Edits, string Results, JsonObject Feature)
    {
        public static GeoServicesEdit Add(JsonObject feature) => new("adds", "addResults", feature);

        public static GeoServicesEdit Update(JsonObject feature) => new("updates", "updateResults", feature);
    }

    private static JsonObject Feature(PublishedParityLayer layer, ParityPosition position, JsonObject attributes)
    {
        var geometry = new JsonObject
        {
            ["x"] = position.X,
            ["y"] = position.Y,
            ["spatialReference"] = new JsonObject { ["wkid"] = layer.Layer.StorageSrid },
        };
        if (position.Z is { } height)
        {
            geometry["z"] = height;
        }

        return new JsonObject { ["geometry"] = geometry, ["attributes"] = attributes };
    }

    private static async Task<ParityWriteResult> ApplyEditsAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, GeoServicesEdit edit)
    {
        var request = $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits";
        var response = await ParityHttp.SendAsync(fixture.Client, new ParityRequest(HttpMethod.Post, request)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["rollbackOnFailure"] = "true",
                [edit.Edits] = new JsonArray(edit.Feature).ToJsonString(),
            }),
        });
        using var document = JsonDocument.Parse(response.Body);
        var result = document.RootElement.TryGetProperty(edit.Results, out var editResults) && editResults.GetArrayLength() == 1
            ? editResults[0]
            : default;
        return result.ValueKind == JsonValueKind.Object && result.GetProperty("success").GetBoolean()
            ? ParityWriteResult.Stored(request, result.GetProperty("objectId").GetInt64(), response.Body)
            : ParityWriteResult.Refused(request, response.Body);
    }
}

public sealed class GrpcWriteSurface : IParityWriteSurface
{
    public string Name => "grpc";

    public Task<ParityWriteResult> CreateAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityPosition position)
        => ApplyEditsAsync(fixture, layer, new Proto.Feature
        {
            Geometry = Point(position),
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = Name } },
        });

    public Task<ParityWriteResult> MoveAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityMove move)
        => ApplyEditsAsync(fixture, layer, new Proto.Feature { Id = move.ObjectId, Geometry = Point(move.To) });

    private static Proto.Geometry Point(ParityPosition position)
    {
        var point = new Proto.PointGeometry { X = position.X, Y = position.Y };
        if (position.Z is { } height)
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
            return result.Success
                ? ParityWriteResult.Stored(request.ToString(), result.ObjectId, response.ToString())
                : ParityWriteResult.Refused(request.ToString(), response.ToString());
        }
        catch (RpcException exception)
        {
            return ParityWriteResult.Refused(request.ToString(), exception.Status.Detail);
        }
    }
}
