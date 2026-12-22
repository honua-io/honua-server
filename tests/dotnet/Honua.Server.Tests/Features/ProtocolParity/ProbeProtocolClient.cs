// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

internal sealed record WfsTypeInfo(string Namespace, string LocalName, string GeometryProperty);

internal sealed class ProbeProtocolClient(ProtocolParityFixture fixture)
{
    public async Task<WfsTypeInfo> ReadWfsTypeAsync(ProbeLayer layer)
    {
        var schema = XDocument.Parse(await fixture.Client.GetStringAsync(
            $"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={Uri.EscapeDataString(layer.WfsTypeName)}"));
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        var geom = schema.Descendants(xsd + "element")
            .Single(el => ((string?)el.Attribute("type"))?.StartsWith("gml:", StringComparison.Ordinal) == true)
            .Attribute("name")!.Value;
        return new WfsTypeInfo(schema.Root!.Attribute("targetNamespace")!.Value, layer.WfsTypeName[(layer.WfsTypeName.IndexOf(':') + 1)..], geom);
    }

    public async Task<string> SendFeatureServerBatchAsync(
        string request,
        (string IdField, long TargetId) target,
        (string AddName, string Rollback) spec)
    {
        var add = new JsonObject
        {
            ["geometry"] = new JsonObject { ["x"] = 3.0, ["y"] = 4.0, ["spatialReference"] = new JsonObject { ["wkid"] = 4326 } },
            ["attributes"] = new JsonObject { ["name"] = spec.AddName, ["note"] = "ok" }
        };
        var update = new JsonObject
        {
            ["attributes"] = new JsonObject { [target.IdField] = target.TargetId, ["note"] = ProbeLayerHarness.RejectedNote }
        };
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["rollbackOnFailure"] = spec.Rollback,
            ["adds"] = new JsonArray(add).ToJsonString(),
            ["updates"] = new JsonArray(update).ToJsonString()
        });
        using var resp = await fixture.Client.PostAsync(request, form);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    public async Task<(int Status, string Body)> SendWfsBatchAsync(
        WfsTypeInfo type,
        (string Rid, string AddName) spec,
        string rollback)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0" rollbackOnFailure="{{rollback}}"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:pt="{{type.Namespace}}">
              <wfs:Insert><pt:{{type.LocalName}}><pt:name>{{spec.AddName}}</pt:name><pt:note>ok</pt:note>
                <pt:{{type.GeometryProperty}}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>4 3</gml:pos></gml:Point></pt:{{type.GeometryProperty}}>
              </pt:{{type.LocalName}}></wfs:Insert>
              <wfs:Update typeName="pt:{{type.LocalName}}">
                <wfs:Property><wfs:ValueReference>note</wfs:ValueReference><wfs:Value>{{ProbeLayerHarness.RejectedNote}}</wfs:Value></wfs:Property>
                <fes:Filter><fes:ResourceId rid="{{spec.Rid}}" /></fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public static Proto.ApplyEditsRequest BuildGrpcMixedRequest(ProbeLayer layer, long targetId, (string AddName, bool Rollback) spec)
        => new()
        {
            ServiceId = layer.ServiceName,
            LayerId = layer.ServiceLayerIndex,
            RollbackOnFailure = spec.Rollback,
            Adds =
            {
                new Proto.Feature
                {
                    Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = 3, Y = 4 } },
                    Attributes = { ["name"] = new Proto.AttributeValue { StringValue = spec.AddName }, ["note"] = new Proto.AttributeValue { StringValue = "ok" } }
                }
            },
            Updates =
            {
                new Proto.Feature
                {
                    Id = targetId,
                    Attributes = { ["note"] = new Proto.AttributeValue { StringValue = ProbeLayerHarness.RejectedNote } }
                }
            }
        };

    public async Task<(int Status, string Body)> SendGeoJsonPutAsync(string url, object payload)
    {
        using var body = GeoJsonContent(payload);
        using var resp = await fixture.Client.PutAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<(int Status, string Body)> SendMergePatchAsync(string url, object payload)
    {
        using var body = MergePatchContent(payload);
        using var resp = await fixture.Client.PatchAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<(int Status, string Body)> SendJsonPatchAsync(string url, object payload)
    {
        using var body = JsonContent(payload);
        using var resp = await fixture.Client.PatchAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<(int Status, string Body)> SendJsonPutAsync(string url, object payload)
    {
        using var body = JsonContent(payload);
        using var resp = await fixture.Client.PutAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<long> UploadAttachmentAsync(ProbeLayer layer, long featureId, string text)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain");
        form.Add(file, "attachment", "probe.txt");
        using var resp = await fixture.Client.PostAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/{featureId}/addAttachment", form);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("addAttachmentResult").GetProperty("objectId").GetInt64();
    }

    public async Task<(int Status, string Body)> SendWfsUpdateNameAsync(WfsTypeInfo type, string rid, string name)
        => await SendWfsSinglePropertyUpdateAsync(type, rid, ("name", name));

    public async Task<(int Status, string Body)> SendWfsUpdateSecretAsync(WfsTypeInfo type, string rid, string value)
        => await SendWfsSinglePropertyUpdateAsync(type, rid, ("secret_code", value));

    public async Task<(int Status, string Body)> SendWfsReplaceSecretAsync(WfsTypeInfo type, string rid, string value)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:pt="{{type.Namespace}}">
              <wfs:Replace>
                <pt:{{type.LocalName}}><pt:name>r</pt:name><pt:secret_code>{{value}}</pt:secret_code>
                  <pt:{{type.GeometryProperty}}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>2 1</gml:pos></gml:Point></pt:{{type.GeometryProperty}}>
                </pt:{{type.LocalName}}>
                <fes:Filter><fes:ResourceId rid="{{rid}}" /></fes:Filter>
              </wfs:Replace>
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<(int Status, string Body)> SendGeoServicesUpdateAsync(ProbeLayer layer, long rowId, JsonObject attributes)
    {
        var feature = new JsonObject { ["attributes"] = attributes };
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["rollbackOnFailure"] = "true",
            ["updates"] = new JsonArray(feature).ToJsonString()
        });
        using var resp = await fixture.Client.PostAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits", form);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<(int Status, string Body)> SendGrpcUpdateAsync(ProbeLayer layer, long rowId, Dictionary<string, string> attributes)
    {
        using var channel = CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var feature = new Proto.Feature { Id = rowId };
        foreach (var (k, v) in attributes)
        {
            feature.Attributes[k] = new Proto.AttributeValue { StringValue = v };
        }

        try
        {
            var resp = await client.ApplyEditsAsync(
                new Proto.ApplyEditsRequest { ServiceId = layer.ServiceName, LayerId = layer.ServiceLayerIndex, RollbackOnFailure = true, Updates = { feature } },
                GrpcHeaders());
            return (200, resp.ToString());
        }
        catch (RpcException ex)
        {
            return ((int)ex.StatusCode, ex.Status.Detail);
        }
    }

    public GrpcChannel CreateGrpcChannel()
        => GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.Host.CreateHandler())
        });

    public Metadata GrpcHeaders()
    {
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (fixture.Host.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", fixture.Host.CurrentSchema);
        }

        return headers;
    }

    public static object GeoPoint(double x, double y) => new { type = "Point", coordinates = new[] { x, y } };

    public static StringContent JsonContent(object body)
        => new(JsonSerializer.Serialize(body, ProbeLayerHarness.JsonOptions), Encoding.UTF8, "application/json");

    public static StringContent GeoJsonContent(object body)
        => new(JsonSerializer.Serialize(body, ProbeLayerHarness.JsonOptions), Encoding.UTF8, "application/geo+json");

    public static StringContent MergePatchContent(object body)
        => new(JsonSerializer.Serialize(body, ProbeLayerHarness.JsonOptions), Encoding.UTF8, "application/merge-patch+json");

    private async Task<(int Status, string Body)> SendWfsSinglePropertyUpdateAsync(WfsTypeInfo type, string rid, (string Name, string Value) prop)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
              xmlns:pt="{{type.Namespace}}">
              <wfs:Update typeName="pt:{{type.LocalName}}">
                <wfs:Property><wfs:ValueReference>{{prop.Name}}</wfs:ValueReference><wfs:Value>{{prop.Value}}</wfs:Value></wfs:Property>
                <fes:Filter><fes:ResourceId rid="{{rid}}" /></fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }
}
