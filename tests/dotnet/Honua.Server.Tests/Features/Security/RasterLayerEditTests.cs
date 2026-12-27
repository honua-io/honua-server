// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Middleware;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

// A raster has no features to edit, whatever its service allows. Each request is first made to the feature layer, where
// it succeeds.
[Collection("Database")]
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Update)]
public sealed partial class RasterLayerEditTests(RasterCatalogFixture fixture) : IClassFixture<RasterCatalogFixture>
{
    public enum Caller
    {
        Editor,
        Anonymous,
    }

    private const string Json = "application/json";
    private const string GeoJson = "application/geo+json";
    private const string UrlForm = "application/x-www-form-urlencoded";
    private const string FormData = "multipart/form-data; boundary=part";
    private const string Rest = "/rest/services/{service}/FeatureServer/0";
    private const string Point = """{"type":"Point","coordinates":[-122.4,37.4]}""";

    private static readonly XNamespace _wfs = "http://www.opengis.net/wfs/2.0";
    private static readonly AccessPolicy _editorWrites = new() { AllowAnonymous = true, AllowedWriteRoles = [RasterCatalogFixture.Editor] };
    private static readonly AccessPolicy _anyoneWrites = new() { AllowAnonymous = true, AllowAnonymousWrite = true };

    private static readonly Dictionary<string, (string Method, string Path, string? Body, string Type)> _requests = new(StringComparer.Ordinal)
    {
        ["ogc add"] = ("POST", "/ogc/features/collections/0/items", $$$"""{"type":"Feature","geometry":{{{Point}}},"properties":{"name":"ADDED"}}""", GeoJson),
        ["ogc replace"] = ("PUT", "/ogc/features/collections/0/items/1", $$$"""{"type":"Feature","id":1,"geometry":{{{Point}}},"properties":{"name":"CHANGED"}}""", GeoJson),
        ["ogc change"] = ("PATCH", "/ogc/features/collections/0/items/1", """{"type":"Feature","properties":{"name":"CHANGED"}}""", "application/merge-patch+json"),
        ["ogc delete"] = ("DELETE", "/ogc/features/collections/0/items/1", null, Json),
        ["ogc batch delete"] = ("POST", "/ogc/features/collections/0/items/batch", """{"operations":[{"id":"1","type":"DELETE","featureId":"1"}]}""", Json),
        ["rest add"] = ("POST", Rest + "/addFeatures", "f=json&features=[{\"attributes\":{\"name\":\"ADDED\"},\"geometry\":{\"x\":-122.4,\"y\":37.4}}]", UrlForm),
        ["rest update"] = ("POST", Rest + "/updateFeatures", "f=json&features=[{\"attributes\":{\"objectid\":1,\"name\":\"CHANGED\"}}]", UrlForm),
        ["rest delete"] = ("POST", Rest + "/deleteFeatures", "f=json&objectIds=1", UrlForm),
        ["rest delete where"] = ("POST", Rest + "/deleteFeatures", "f=json&where=1=1", UrlForm),
        ["rest applyEdits"] = ("POST", Rest + "/applyEdits", "f=json&deletes=1", UrlForm),
        ["rest service applyEdits"] = ("POST", "/rest/services/{service}/FeatureServer/applyEdits", "f=json&edits=[{\"id\":0,\"deletes\":[1]}]", UrlForm),
        ["rest calculate"] = ("POST", Rest + "/calculate", "f=json&where=1=1&calcExpression=[{\"field\":\"name\",\"value\":\"CHANGED\"}]", UrlForm),
        ["rest add attachment"] = ("POST", Rest + "/1/addAttachment", FileForm("ADDED"), FormData),
        ["rest update attachment"] = ("POST", Rest + "/1/updateAttachment", "--part\r\nContent-Disposition: form-data; name=\"attachmentId\"\r\n\r\n900001\r\n" + FileForm("CHANGED"), FormData),
        ["rest delete attachment"] = ("POST", Rest + "/1/deleteAttachments", "f=json&attachmentIds=900001", UrlForm),
        ["odata add"] = ("POST", "/odata/Layers(0)/Features", $$$"""{"LayerId":0,"Geometry":{{{Point}}},"Attributes":{"name":"ADDED"}}""", Json),
        ["odata change"] = ("PATCH", "/odata/Features(LayerId=0,ObjectId=1)", """{"Attributes":{"name":"CHANGED"}}""", Json),
        ["odata delete"] = ("DELETE", "/odata/Features(LayerId=0,ObjectId=1)", null, Json),
        ["odata batch"] = ("POST", "/odata/$batch", """{"requests":[{"id":"1","method":"DELETE","url":"Features(LayerId=0,ObjectId=1)"}]}""", Json),
    };

    private static readonly Dictionary<string, Action<Proto.ServiceLayerEdits>> _grpcEdits = new(StringComparer.Ordinal)
    {
        ["add"] = static edits => edits.Adds.Add(new Proto.Feature { Geometry = new() { Point = new() { X = -122.4, Y = 37.4 } }, Attributes = { ["name"] = Text("ADDED") } }),
        ["update"] = static edits => edits.Updates.Add(new Proto.Feature { Id = 1, Attributes = { ["name"] = Text("CHANGED") } }),
        ["delete"] = static edits => edits.Deletes.Add(1),
    };

    public static TheoryData<string, Caller> Requests => ForEachCaller(_requests.Keys);

    public static TheoryData<string, Caller> GrpcEdits => ForEachCaller(_grpcEdits.Keys);

    [IntegrationTheory]
    [MemberData(nameof(Requests))]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/updateAttachment")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    [Endpoint("DELETE /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    [Endpoint("POST /odata/$batch")]
    public async Task RasterLayer_TakesNoFeatureEdit(string name, Caller caller)
    {
        using var client = await ClientOfAsync(caller);
        await ExpectOnlyTheFeatureLayerChangesAsync(caller, service => SendAsync(client, name, service));
    }

    [IntegrationTheory]
    [MemberData(nameof(GrpcEdits))]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    public async Task RasterLayer_TakesNoFeatureEditOverGrpc(string name, Caller caller)
    {
        using var client = await ClientOfAsync(caller);
        using var channel = Channel();
        var grpc = new Proto.FeatureService.FeatureServiceClient(channel);
        var edits = new Proto.ServiceLayerEdits { LayerId = 0 };
        _grpcEdits[name](edits);
        Func<string, Task<string>>[] calls =
        [
            service => AnswerAsync(() => grpc.ApplyEditsAsync(LayerEdits(service, edits), Headers(client)).ResponseAsync),
            service => AnswerAsync(() => grpc.ApplyServiceEditsAsync(
                new Proto.ApplyServiceEditsRequest { ServiceId = service, RollbackOnFailure = true, Edits = { edits } }, Headers(client)).ResponseAsync),
        ];
        foreach (var call in calls)
        {
            await ExpectOnlyTheFeatureLayerChangesAsync(caller, call);

            fixture.PublishForEditing(PolicyFor(caller));
            await ExpectRefusalAsync(call);
            fixture.DescribeRasterAsFeatures();
            await ExpectRefusalAsync(call);
        }
    }

    private static Proto.ApplyEditsRequest LayerEdits(string service, Proto.ServiceLayerEdits edits)
        => new()
        {
            ServiceId = service,
            LayerId = edits.LayerId,
            RollbackOnFailure = true,
            Adds = { edits.Adds },
            Updates = { edits.Updates },
            Deletes = { edits.Deletes },
        };

    [IntegrationTheory]
    [InlineData(Caller.Editor)]
    [InlineData(Caller.Anonymous)]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /wfs")]
    public async Task RasterLayer_TakesNoWfsDelete(Caller caller)
    {
        using var client = await ClientOfAsync(caller);
        await ExpectOnlyTheFeatureLayerChangesAsync(caller, async _ =>
        {
            var capabilities = XDocument.Parse(await client.GetStringAsync("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0"));
            var types = capabilities.Descendants(_wfs + "FeatureType").Select(static type => type.Element(_wfs + "Name")!.Value).ToArray();
            types.Should().NotBeEmpty();
            var answers = new List<string>();
            foreach (var type in types)
            {
                using var content = new StringContent(WfsDelete(type), Encoding.UTF8, "application/xml");
                using var response = await client.PostAsync("/wfs", content);
                answers.Add($"{(int)response.StatusCode} {type} {await response.Content.ReadAsStringAsync()}");
            }

            return string.Join('\n', answers);
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Infrastructure)]
    [Operation(Operations.TestInfrastructure)]
    public void InstalledServer_HasOneFeatureWriterAndItChecksTheLayer()
    {
        using var scope = fixture.App.Services.CreateScope();

        scope.ServiceProvider.GetServices<IFeatureWriter>().Should().ContainSingle()
            .Which.Should().BeOfType<SourceBackedWriteGuardFeatureWriter>();
    }

    [IntegrationTheory]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("delete")]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/UploadAttachment")]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task RasterLayer_TakesNoAttachmentOverGrpc(string edit)
    {
        using var client = await fixture.EditorAsync();
        using var channel = Channel();
        var grpc = new Proto.FeatureService.FeatureServiceClient(channel);
        await ExpectOnlyTheFeatureLayerChangesAsync(Caller.Editor, service =>
        {
            var parent = new Proto.AttachmentParent { ServiceId = service, LayerId = 0, ObjectId = 1 };
            var key = Guid.NewGuid().ToString("N");
            return edit == "delete"
                ? AnswerAsync(() => grpc.DeleteAttachmentAsync(
                    new Proto.DeleteAttachmentRequest { Parent = parent, AttachmentId = 900001, IdempotencyKey = key }, Headers(client)).ResponseAsync)
                : AnswerAsync(() => grpc.UploadAttachmentAsync(Upload(edit, key, parent), Headers(client)).ResponseAsync);
        });
    }

    private static Proto.UploadAttachmentRequest Upload(string edit, string key, Proto.AttachmentParent parent)
    {
        var content = ByteString.CopyFromUtf8(edit);
        var upload = new Proto.AttachmentUpload
        {
            Parent = parent,
            Name = "edit.txt",
            ContentType = "text/plain",
            IdempotencyKey = key,
            SizeBytes = content.Length,
            Sha256 = ByteString.CopyFrom(SHA256.HashData(content.Span)),
        };
        if (edit == "update")
        {
            upload.ReplaceAttachmentId = 900001;
        }

        return new Proto.UploadAttachmentRequest { Upload = upload, Content = content };
    }

    private static string FileForm(string text)
        => $"--part\r\nContent-Disposition: form-data; name=\"attachment\"; filename=\"edit.txt\"\r\nContent-Type: text/plain\r\n\r\n{text}\r\n--part--\r\n";

    private static string WfsDelete(string type)
        => $"""
            <wfs:Transaction service="WFS" version="2.0.0" xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="{type}"><fes:Filter><fes:ResourceId rid="{type.Replace(':', '.')}.1"/></fes:Filter></wfs:Delete>
            </wfs:Transaction>
            """;

    private Task<HttpClient> ClientOfAsync(Caller caller)
        => caller == Caller.Editor ? fixture.EditorAsync() : Task.FromResult(fixture.App.CreateClient());

    private static AccessPolicy PolicyFor(Caller caller) => caller == Caller.Editor ? _editorWrites : _anyoneWrites;

    private async Task ExpectOnlyTheFeatureLayerChangesAsync(Caller caller, Func<string, Task<string>> edit)
    {
        var policy = PolicyFor(caller);
        await fixture.RestoreAsync();
        var stored = await fixture.StoredAsync();
        fixture.PublishForEditing(policy);
        var accepted = await edit(RasterCatalogFixture.FeatureService);
        (await fixture.StoredAsync()).Should().NotBe(stored, accepted);

        await fixture.RestoreAsync();
        foreach (var order in Enum.GetValues<RasterCatalogFixture.CatalogOrder>())
        {
            fixture.PublishForEditing(policy, order);
            fixture.WithdrawFeatureLayer();
            await ExpectRefusalAsync(edit);
            fixture.DescribeRasterAsFeatures();
            await ExpectRefusalAsync(edit);
            fixture.PublishRasterAsFeatureLayer();
            await ExpectRefusalAsync(edit);
        }
    }

    private async Task ExpectRefusalAsync(Func<string, Task<string>> edit)
    {
        var stored = await fixture.StoredAsync();

        var refused = await edit(RasterCatalogFixture.RasterService);

        (await fixture.StoredAsync()).Should().Be(stored, refused);
        refused.Should().NotStartWith("500").And.NotStartWith("Internal").And.NotStartWith("Unknown");
    }

    private static async Task<string> SendAsync(HttpClient client, string name, string service)
    {
        var (method, path, body, type) = _requests[name];
        using var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{service}", service, StringComparison.Ordinal));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, MediaTypeHeaderValue.Parse(type));
        }

        using var response = await client.SendAsync(request);
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
    }

    private static async Task<string> AnswerAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return $"{await call()}";
        }
        catch (RpcException exception)
        {
            return $"{exception.StatusCode} {exception.Status.Detail}";
        }
    }

    private GrpcChannel Channel()
        => GrpcChannel.ForAddress(
            "http://localhost",
            new GrpcChannelOptions { HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.App.CreateHandler()) });

    private Metadata Headers(HttpClient caller)
    {
        var headers = new Metadata { { "X-Honua-Test-Schema", fixture.App.CurrentSchema! } };
        if (caller.DefaultRequestHeaders.Authorization is { } token)
        {
            headers.Add("Authorization", token.ToString());
            headers.Add("Referer", caller.DefaultRequestHeaders.Referrer!.ToString());
        }

        return headers;
    }

    private static Proto.AttributeValue Text(string value) => new() { StringValue = value };

    private static TheoryData<string, Caller> ForEachCaller(IEnumerable<string> names)
    {
        var data = new TheoryData<string, Caller>();
        foreach (var name in names)
        {
            data.Add(name, Caller.Editor);
            data.Add(name, Caller.Anonymous);
        }

        return data;
    }
}
