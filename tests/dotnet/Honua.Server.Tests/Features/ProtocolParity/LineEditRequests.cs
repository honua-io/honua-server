// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Grpc.Core;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

internal readonly record struct LinePosition(double Longitude, double Latitude);

// Creates ignore the object id.
internal sealed record LineEdit(long ObjectId, IReadOnlyList<LinePosition> Line);

// The same line sent through every protocol that edits features; each answers with the response text.
internal sealed class LineEditRequests(ProtocolParityFixture fixture, ProbeLayer layer)
{
    public static readonly IReadOnlyDictionary<string, Func<LineEditRequests, LineEdit, Task<string>>> All =
        new Dictionary<string, Func<LineEditRequests, LineEdit, Task<string>>>
        {
            ["ogc-features create"] = static (requests, edit) => requests.SendOgcAsync(HttpMethod.Post, string.Empty, edit),
            ["ogc-features replace"] = static (requests, edit) => requests.SendOgcAsync(HttpMethod.Put, $"/{edit.ObjectId}", edit),
            ["ogc-features patch"] = static (requests, edit) => requests.SendOgcAsync(HttpMethod.Patch, $"/{edit.ObjectId}", edit),
            ["ogc-features batch"] = static (requests, edit) => requests.SendOgcBatchAsync(edit),
            ["odata create"] = static (requests, edit) => requests.SendODataCreateAsync(edit),
            ["odata update"] = static (requests, edit) => requests.SendODataUpdateAsync(edit),
            ["odata batch"] = static (requests, edit) => requests.SendODataBatchAsync(edit),
            ["wfs insert"] = static (requests, edit) => requests.SendWfsInsertAsync(edit),
            ["wfs update"] = static (requests, edit) => requests.SendWfsUpdateAsync(edit),
            ["geoservices add"] = static (requests, edit) => requests.SendGeoServicesAsync("adds", edit),
            ["geoservices update"] = static (requests, edit) => requests.SendGeoServicesAsync("updates", edit),
            ["grpc add"] = static (requests, edit) => requests.SendGrpcAsync(static request => request.Adds, new Proto.Feature(), edit),
            ["grpc update"] = static (requests, edit) => requests.SendGrpcAsync(
                static request => request.Updates, new Proto.Feature { Id = edit.ObjectId }, edit),
        };

    private readonly ProbeProtocolClient _client = new(fixture);

    private Task<string> SendOgcAsync(HttpMethod method, string itemPath, LineEdit edit)
    {
        var mediaType = method == HttpMethod.Patch ? "application/merge-patch+json" : "application/geo+json";
        return SendAsync(method, $"/ogc/features/collections/{layer.StorageLayerId}/items{itemPath}", Content(GeoJsonFeature(edit), mediaType));
    }

    private Task<string> SendOgcBatchAsync(LineEdit edit)
        => SendAsync(HttpMethod.Post, $"/ogc/features/collections/{layer.StorageLayerId}/items/batch", Content(new JsonObject
        {
            ["operations"] = new JsonArray(new JsonObject { ["id"] = "1", ["type"] = "create", ["feature"] = GeoJsonFeature(edit) }),
        }));

    private Task<string> SendODataCreateAsync(LineEdit edit)
        => SendAsync(HttpMethod.Post, $"/odata/Layers({layer.StorageLayerId})/Features", Content(ODataFeature(edit)));

    private Task<string> SendODataUpdateAsync(LineEdit edit)
        => SendAsync(HttpMethod.Patch, $"/odata/Features({layer.StorageLayerId},{edit.ObjectId})", Content(ODataFeature(edit)));

    private Task<string> SendODataBatchAsync(LineEdit edit)
        => SendAsync(HttpMethod.Post, "/odata/$batch", Content(new JsonObject
        {
            ["requests"] = new JsonArray(new JsonObject
            {
                ["id"] = "1",
                ["method"] = "PATCH",
                ["url"] = $"Features(LayerId={layer.StorageLayerId},ObjectId={edit.ObjectId})",
                ["headers"] = new JsonObject { ["Content-Type"] = "application/json" },
                ["body"] = ODataFeature(edit),
            }),
        }));

    private async Task<string> SendWfsInsertAsync(LineEdit edit)
    {
        var type = await _client.ReadWfsTypeAsync(layer);
        return await SendWfsAsync(type, $"""
            <wfs:Insert><pt:{type.LocalName}><pt:name>line</pt:name>
              <pt:{type.GeometryProperty}>{Gml(edit.Line)}</pt:{type.GeometryProperty}>
            </pt:{type.LocalName}></wfs:Insert>
            """);
    }

    private async Task<string> SendWfsUpdateAsync(LineEdit edit)
    {
        var type = await _client.ReadWfsTypeAsync(layer);
        return await SendWfsAsync(type, $"""
            <wfs:Update typeName="pt:{type.LocalName}">
              <wfs:Property><wfs:ValueReference>{type.GeometryProperty}</wfs:ValueReference><wfs:Value>{Gml(edit.Line)}</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="{layer.WfsTypeName.Replace(':', '.')}.{edit.ObjectId}" /></fes:Filter>
            </wfs:Update>
            """);
    }

    private Task<string> SendWfsAsync(WfsTypeInfo type, string action)
        => SendAsync(HttpMethod.Post, "/wfs", new StringContent($"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:pt="{type.Namespace}">{action}</wfs:Transaction>
            """, Encoding.UTF8, "application/xml"));

    private Task<string> SendGeoServicesAsync(string edits, LineEdit edit)
    {
        var feature = new JsonObject
        {
            ["geometry"] = new JsonObject
            {
                ["paths"] = new JsonArray(Positions(edit.Line)),
                ["spatialReference"] = new JsonObject { ["wkid"] = 4326 },
            },
            ["attributes"] = edits == "adds"
                ? new JsonObject { ["name"] = "line" }
                : new JsonObject { [layer.IdField] = edit.ObjectId },
        };
        return SendAsync(
            HttpMethod.Post,
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", [edits] = new JsonArray(feature).ToJsonString() }));
    }

    private async Task<string> SendGrpcAsync(
        Func<Proto.ApplyEditsRequest, ICollection<Proto.Feature>> edits, Proto.Feature feature, LineEdit edit)
    {
        var path = new Proto.CoordinateSequence();
        path.Coords.AddRange(edit.Line.Select(static position => new Proto.Coordinate { X = position.Longitude, Y = position.Latitude }));
        feature.Geometry = new Proto.Geometry { Polyline = new Proto.PolylineGeometry { Paths = { path } } };
        var request = new Proto.ApplyEditsRequest { ServiceId = layer.ServiceName, LayerId = layer.ServiceLayerIndex, RollbackOnFailure = true };
        edits(request).Add(feature);

        using var channel = _client.CreateGrpcChannel();
        try
        {
            var response = await new Proto.FeatureService.FeatureServiceClient(channel).ApplyEditsAsync(request, _client.GrpcHeaders());
            return response.ToString();
        }
        catch (RpcException exception)
        {
            return exception.Status.Detail;
        }
    }

    private async Task<string> SendAsync(HttpMethod method, string path, HttpContent content)
        => (await ParityHttp.SendAsync(fixture.Client, new ParityRequest(method, path) { Content = content })).Body;

    private static StringContent Content(JsonObject body, string mediaType = "application/json")
        => new(body.ToJsonString(), Encoding.UTF8, mediaType);

    private static JsonObject GeoJsonFeature(LineEdit edit) => new()
    {
        ["type"] = "Feature",
        ["geometry"] = GeoJson(edit.Line),
        ["properties"] = new JsonObject { ["name"] = "line" },
    };

    private static JsonObject ODataFeature(LineEdit edit) => new()
    {
        ["Geometry"] = GeoJson(edit.Line),
        ["Attributes"] = new JsonObject { ["name"] = "line" },
    };

    private static JsonObject GeoJson(IReadOnlyList<LinePosition> line)
        => new() { ["type"] = "LineString", ["coordinates"] = Positions(line) };

    private static JsonArray Positions(IReadOnlyList<LinePosition> line)
        => new([.. line.Select(static position => (JsonNode)new JsonArray(position.Longitude, position.Latitude))]);

    // EPSG:4326 positions are latitude first in GML.
    private static string Gml(IReadOnlyList<LinePosition> line)
    {
        var positions = string.Join(' ', line.Select(static position
            => string.Create(CultureInfo.InvariantCulture, $"{position.Latitude} {position.Longitude}")));
        return $"""<gml:LineString srsName="urn:ogc:def:crs:EPSG::4326"><gml:posList>{positions}</gml:posList></gml:LineString>""";
    }
}
