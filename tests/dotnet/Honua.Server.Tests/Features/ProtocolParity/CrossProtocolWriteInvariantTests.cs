// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Grpc.Core;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.FeatureServer, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class CrossProtocolWriteInvariantTests(ProtocolParityFixture fixture)
{
    private readonly ProbeLayerHarness _harness = new(fixture);
    private readonly ProbeProtocolClient _client = new(fixture);

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("PUT /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task MaskedAttribute_OmittedOnUpdateReplacePatch_IsPreservedInPostgres()
    {
        var layer = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"]);
        var rowId = await _harness.InsertRowAsync(layer, "initial", ProbeLayerHarness.SecretValue);
        await using var mask = await _harness.MaskFieldAsync(layer, "secret_code");
        var probeReadBody = await fixture.Client.GetStringAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}");
        probeReadBody.Should().NotContain(ProbeLayerHarness.SecretValue, "secret_code must be masked on read");

        await UpdateWithoutSecretAsync(layer, rowId);
        (await _harness.ReadStoredSecretAsync(layer, rowId)).Should().Be(ProbeLayerHarness.SecretValue);

        await ClearOgcPropertiesAsync(layer, rowId);
        (await _harness.ReadStoredSecretAsync(layer, rowId)).Should().Be(ProbeLayerHarness.SecretValue, "OGC PATCH with properties:null must keep masked field");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task MaskedAttribute_ExplicitlySubmittedByMaskedCaller_MustNotOverwriteHiddenColumn()
    {
        var layer = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"]);
        await using var mask = await _harness.MaskFieldAsync(layer, "secret_code");
        var probeReadId = await _harness.InsertRowAsync(layer, "mask-check", ProbeLayerHarness.SecretValue);
        var probeReadBody = await fixture.Client.GetStringAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{probeReadId}");
        probeReadBody.Should().NotContain(ProbeLayerHarness.SecretValue, "secret_code must be masked on read before testing write tampering");
        var results = new List<string>();

        var outcomes = new List<string>();
        foreach (var protocol in new[] { "ogc-put", "ogc-patch", "odata-patch", "odata-put", "wfs-update", "wfs-replace", "geoservices", "grpc" })
        {
            var rowId = await _harness.InsertRowAsync(layer, "before-" + protocol, ProbeLayerHarness.SecretValue);
            var (status, body) = await AttemptSecretOverwriteAsync(layer, rowId, protocol);
            var stored = await _harness.ReadStoredSecretAsync(layer, rowId);
            outcomes.Add($"{protocol}=HTTP{status},stored={stored}");
            if (!string.Equals(stored, ProbeLayerHarness.SecretValue, StringComparison.Ordinal))
            {
                results.Add($"{protocol} (HTTP {status}): secret_code changed from '{ProbeLayerHarness.SecretValue}' to '{stored}' body='{body}'");
            }
        }

        results.Should().BeEmpty("field-masked callers must not overwrite masked columns ({0})", string.Join("; ", outcomes));
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("DELETE /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task DeclaredCapabilities_UpdateOnlyLayer_RejectsCreateAndDeleteAcrossProtocols()
    {
        var layer = await _harness.PublishProbeLayerAsync(["Query", "Update"]);
        var rowId = await _harness.InsertRowAsync(layer, "seed", ProbeLayerHarness.SecretValue);

        await AssertUpdateOnlyCapabilitiesAsync(layer, rowId);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments")]
    public async Task Attachments_CrossLayerAccess_IsIsolated()
    {
        var layerA = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { EnableAttachments = true });
        var layerB = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { EnableAttachments = true });
        var rowA = await _harness.InsertRowAsync(layerA, "a", ProbeLayerHarness.SecretValue);
        var rowB = await _harness.InsertRowAsync(layerB, "b", ProbeLayerHarness.SecretValue);
        var attachmentId = await _client.UploadAttachmentAsync(layerA, rowA, "hello-cross-layer");

        using var download = await fixture.Client.GetAsync(
            $"/rest/services/{layerB.ServiceName}/FeatureServer/{layerB.ServiceLayerIndex}/{rowB}/attachments/{attachmentId}");
        var downloadBody = await download.Content.ReadAsStringAsync();
        downloadBody.Should().NotContain("hello-cross-layer", "layer B must never return layer A's attachment bytes");
        using var downloadDoc = JsonDocument.Parse(downloadBody);
        downloadDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404);

        using var deleteForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["attachmentIds"] = attachmentId.ToString(CultureInfo.InvariantCulture)
        });
        using var deleteResp = await fixture.Client.PostAsync(
            $"/rest/services/{layerB.ServiceName}/FeatureServer/{layerB.ServiceLayerIndex}/{rowB}/deleteAttachments",
            deleteForm);
        var deleteDoc = JsonDocument.Parse(await deleteResp.Content.ReadAsStringAsync());
        deleteDoc.RootElement.GetProperty("deleteAttachmentResults")[0].GetProperty("success").GetBoolean().Should().BeFalse();

        using var downloadOriginal = await fixture.Client.GetAsync(
            $"/rest/services/{layerA.ServiceName}/FeatureServer/{layerA.ServiceLayerIndex}/{rowA}/attachments/{attachmentId}");
        downloadOriginal.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task UpdateWithoutSecretAsync(ProbeLayer layer, long rowId)
    {
        using var ogcPutBody = ProbeProtocolClient.GeoJsonContent(new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(1, 2), properties = new { name = "ogc-put" } });
        using var ogcPut = await fixture.Client.PutAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}", ogcPutBody);
        ogcPut.StatusCode.Should().Be(HttpStatusCode.OK, await ogcPut.Content.ReadAsStringAsync());

        using var ogcPatchBody = ProbeProtocolClient.MergePatchContent(new { properties = new { name = "ogc-patch" } });
        using var ogcPatch = await fixture.Client.PatchAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}", ogcPatchBody);
        ogcPatch.StatusCode.Should().Be(HttpStatusCode.OK, await ogcPatch.Content.ReadAsStringAsync());

        using var odataPatchBody = ProbeProtocolClient.JsonContent(new { Attributes = new { name = "odata-patch" } });
        using var odataPatch = await fixture.Client.PatchAsync($"/odata/Features({layer.StorageLayerId},{rowId})", odataPatchBody);
        odataPatch.StatusCode.Should().Be(HttpStatusCode.OK, await odataPatch.Content.ReadAsStringAsync());

        using var odataPutBody = ProbeProtocolClient.JsonContent(new { Geometry = ProbeProtocolClient.GeoPoint(1, 2), Attributes = new { name = "odata-put" } });
        using var odataPut = await fixture.Client.PutAsync($"/odata/Features({layer.StorageLayerId},{rowId})", odataPutBody);
        odataPut.StatusCode.Should().Be(HttpStatusCode.OK, await odataPut.Content.ReadAsStringAsync());

        var type = await _client.ReadWfsTypeAsync(layer);
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{rowId}";
        var wfs = await _client.SendWfsUpdateNameAsync(type, rid, "wfs-update");
        wfs.Status.Should().Be(200, wfs.Body);

        await _client.SendGeoServicesUpdateAsync(layer, rowId, new JsonObject { [layer.IdField] = rowId, ["name"] = "fs" });
        await _client.SendGrpcUpdateAsync(layer, rowId, new Dictionary<string, string> { ["name"] = "grpc" });
    }

    private async Task ClearOgcPropertiesAsync(ProbeLayer layer, long rowId)
    {
        using var body = ProbeProtocolClient.MergePatchContent(new { properties = (object?)null });
        using var resp = await fixture.Client.PatchAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> AttemptSecretOverwriteAsync(ProbeLayer layer, long rowId, string protocol)
    {
        const string tampered = "TAMPERED-VALUE";
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{rowId}";
        return protocol switch
        {
            "ogc-put" => await _client.SendGeoJsonPutAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}",
                new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(1, 2), properties = new { name = "x", secret_code = tampered } }),
            "ogc-patch" => await _client.SendMergePatchAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}",
                new { properties = new { secret_code = tampered } }),
            "odata-patch" => await _client.SendJsonPatchAsync($"/odata/Features({layer.StorageLayerId},{rowId})",
                new { Attributes = new { secret_code = tampered } }),
            "odata-put" => await _client.SendJsonPutAsync($"/odata/Features({layer.StorageLayerId},{rowId})",
                new { Geometry = ProbeProtocolClient.GeoPoint(1, 2), Attributes = new { name = "x", secret_code = tampered } }),
            "wfs-update" => await _client.SendWfsUpdateSecretAsync(await _client.ReadWfsTypeAsync(layer), rid, tampered),
            "wfs-replace" => await _client.SendWfsReplaceSecretAsync(await _client.ReadWfsTypeAsync(layer), rid, tampered),
            "geoservices" => await _client.SendGeoServicesUpdateAsync(layer, rowId, new JsonObject { [layer.IdField] = rowId, ["secret_code"] = tampered }),
            "grpc" => await _client.SendGrpcUpdateAsync(layer, rowId, new Dictionary<string, string> { ["secret_code"] = tampered }),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null)
        };
    }

    private async Task AssertUpdateOnlyCapabilitiesAsync(ProbeLayer layer, long rowId)
    {
        using var ogcCreateBody = ProbeProtocolClient.GeoJsonContent(new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(1, 2), properties = new { name = "x" } });
        using var ogcCreate = await fixture.Client.PostAsync($"/ogc/features/collections/{layer.StorageLayerId}/items", ogcCreateBody);
        await AssertOgcMethodNotAllowedAsync(ogcCreate, "Create edits are not enabled");
        using var ogcDelete = await fixture.Client.DeleteAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}");
        await AssertOgcMethodNotAllowedAsync(ogcDelete, "Delete edits are not enabled");
        using var odataCreateBody = ProbeProtocolClient.JsonContent(new { Geometry = ProbeProtocolClient.GeoPoint(1, 2), Attributes = new { name = "x" } });
        using var odataCreate = await fixture.Client.PostAsync($"/odata/Layers({layer.StorageLayerId})/Features", odataCreateBody);
        await AssertODataMethodNotAllowedAsync(odataCreate, "Create edits are not enabled");
        using var odataDelete = await fixture.Client.DeleteAsync($"/odata/Features({layer.StorageLayerId},{rowId})");
        await AssertODataMethodNotAllowedAsync(odataDelete, "Delete edits are not enabled");
        await AssertGeoServicesDeleteDeniedAsync(layer, rowId);
        await AssertGrpcDeleteDeniedAsync(layer, rowId);
        await AssertWfsUpdateOnlyAsync(layer, rowId);
    }

    private static async Task AssertOgcMethodNotAllowedAsync(HttpResponseMessage response, string expectedDetail)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(405);
        doc.RootElement.GetProperty("detail").GetString().Should().Contain(expectedDetail);
    }

    private static async Task AssertODataMethodNotAllowedAsync(HttpResponseMessage response, string expectedMessage)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed, body);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("error", out var error).Should().BeTrue(body);
        error.GetProperty("message").GetString().Should().Contain(expectedMessage);
    }

    private async Task AssertGeoServicesDeleteDeniedAsync(ProbeLayer layer, long rowId)
    {
        using var fsForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["deletes"] = rowId.ToString(CultureInfo.InvariantCulture)
        });
        using var fsResp = await fixture.Client.PostAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits", fsForm);
        var fsBody = await fsResp.Content.ReadAsStringAsync();
        using var fsDoc = JsonDocument.Parse(fsBody);
        fsDoc.RootElement.TryGetProperty("error", out var fsError).Should().BeTrue(fsBody);
        fsError.GetProperty("code").GetInt32().Should().Be(400, fsBody);
        fsError.GetProperty("message").GetString().Should().Be("Bad Request", fsBody);
        fsError.GetProperty("details").EnumerateArray().Select(d => d.GetString())
            .Should().Contain(d => d != null && d.Contains("Delete edits are not enabled", StringComparison.Ordinal));
    }

    private async Task AssertGrpcDeleteDeniedAsync(ProbeLayer layer, long rowId)
    {
        using var grpcChannel = _client.CreateGrpcChannel();
        var grpcClient = new Proto.FeatureService.FeatureServiceClient(grpcChannel);
        Func<Task> grpcDelete = async () => await grpcClient.ApplyEditsAsync(
            new Proto.ApplyEditsRequest { ServiceId = layer.ServiceName, LayerId = layer.ServiceLayerIndex, Deletes = { rowId } },
            _client.GrpcHeaders());
        var ex = await grpcDelete.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        ex.Which.Status.Detail.Should().Contain("Delete edits are not enabled");
    }

    private async Task AssertWfsUpdateOnlyAsync(ProbeLayer layer, long rowId)
    {
        var wfsType = await _client.ReadWfsTypeAsync(layer);
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{rowId}";
        var wfsDelete = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="{{layer.WfsTypeName}}"><fes:Filter><fes:ResourceId rid="{{rid}}" /></fes:Filter></wfs:Delete>
            </wfs:Transaction>
            """;
        using var wfsDelContent = new StringContent(wfsDelete, Encoding.UTF8, "application/xml");
        using var wfsDelResp = await fixture.Client.PostAsync("/wfs", wfsDelContent);
        var wfsDelBody = await wfsDelResp.Content.ReadAsStringAsync();
        wfsDelResp.StatusCode.Should().Be(HttpStatusCode.Forbidden, wfsDelBody);
        wfsDelResp.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        wfsDelBody.Should().Contain("ExceptionReport");
        wfsDelBody.Should().Contain("OperationNotSupported");
        var wfsUpdate = await _client.SendWfsUpdateNameAsync(wfsType, rid, "allowed-update");
        wfsUpdate.Status.Should().Be(200, wfsUpdate.Body);
    }
}
