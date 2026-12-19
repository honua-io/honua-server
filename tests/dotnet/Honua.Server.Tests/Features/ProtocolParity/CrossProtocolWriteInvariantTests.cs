// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Grpc.Core;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.FeatureServer, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed partial class CrossProtocolWriteInvariantTests(ProtocolParityFixture fixture)
{
    private const string SecretValue = "TOP-SECRET-123";
    private const string RejectedNote = "REJECT_BY_DB";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /odata/$batch")]
    public async Task ODataAtomicChangeSet_WhenDatabaseRollsBackLaterUpdate_ReportsNoCommittedStatuses()
    {
        var layer = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { AddRejectConstraint = true });
        var targetId = await InsertRowAsync(layer, "existing", SecretValue);
        var createdName = "rolled-back-" + Guid.NewGuid().ToString("N")[..8];
        var batchBody = BuildODataAtomicRollbackBody(layer.StorageLayerId, targetId, createdName);

        using var batchContent = JsonContent(batchBody);
        using var response = await fixture.Client.PostAsync("/odata/$batch", batchContent);
        var payload = await response.Content.ReadAsStringAsync();

        (await CountByNameAsync(layer, createdName)).Should().Be(0, "the atomic changeset must roll back the earlier POST in Postgres");
        using var doc = JsonDocument.Parse(payload);
        var statuses = doc.RootElement.GetProperty("responses").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, item => item.GetProperty("status").GetInt32());
        using (new AssertionScope(payload))
        {
            statuses["u1"].Should().BeGreaterThanOrEqualTo(400);
            statuses["c1"].Should().BeGreaterThanOrEqualTo(400, "a rolled-back POST must not report 201 Created");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialFailure_RollbackModes_EnforceAtomicityAcrossProtocols()
    {
        var layer = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { AddRejectConstraint = true });
        var targetId = await InsertRowAsync(layer, "seed", SecretValue);
        var tag = Guid.NewGuid().ToString("N")[..6];

        await AssertFeatureServerRollbackAsync(layer, targetId, $"fs-{tag}");
        await AssertWfsRollbackAsync(layer, targetId, $"wfs-{tag}");
        await AssertOgcBatchRollbackAsync(layer, targetId, $"ogc-{tag}");
        await AssertGrpcRollbackAsync(layer, targetId, $"grpc-{tag}");
    }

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
        var layer = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"]);
        var rowId = await InsertRowAsync(layer, "initial", SecretValue);
        await using var mask = await MaskFieldAsync(layer, "secret_code");
        var probeReadBody = await fixture.Client.GetStringAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}");
        probeReadBody.Should().NotContain(SecretValue, "secret_code must be masked on read");

        await UpdateWithoutSecretAsync(layer, rowId);
        (await ReadStoredSecretAsync(layer, rowId)).Should().Be(SecretValue);

        await ClearOgcPropertiesAsync(layer, rowId);
        (await ReadStoredSecretAsync(layer, rowId)).Should().Be(SecretValue, "OGC PATCH with properties:null must keep masked field");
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
        var layer = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"]);
        await using var mask = await MaskFieldAsync(layer, "secret_code");
        var probeReadId = await InsertRowAsync(layer, "mask-check", SecretValue);
        var probeReadBody = await fixture.Client.GetStringAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{probeReadId}");
        probeReadBody.Should().NotContain(SecretValue, "secret_code must be masked on read before testing write tampering");
        var results = new List<string>();

        var outcomes = new List<string>();
        foreach (var protocol in new[] { "ogc-put", "ogc-patch", "odata-patch", "odata-put", "wfs-update", "wfs-replace", "geoservices", "grpc" })
        {
            var rowId = await InsertRowAsync(layer, "before-" + protocol, SecretValue);
            var (status, body) = await AttemptSecretOverwriteAsync(layer, rowId, protocol);
            var stored = await ReadStoredSecretAsync(layer, rowId);
            outcomes.Add($"{protocol}=HTTP{status},stored={stored}");
            if (!string.Equals(stored, SecretValue, StringComparison.Ordinal))
            {
                results.Add($"{protocol} (HTTP {status}): secret_code changed from '{SecretValue}' to '{stored}' body='{body}'");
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
        var layer = await PublishProbeLayerAsync(["Query", "Update"]);
        var rowId = await InsertRowAsync(layer, "seed", SecretValue);

        await AssertUpdateOnlyCapabilitiesAsync(layer, rowId);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task DuplicateUpdateTargetInSingleBatch_IsRejectedCleanly()
    {
        var layer = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"]);
        var rowId = await InsertRowAsync(layer, "seed", SecretValue);

        var ogcBatch = new
        {
            operations = new object[]
            {
                new { id = "u1", type = "UPDATE", featureId = rowId.ToString(CultureInfo.InvariantCulture), feature = new { type = "Feature", geometry = GeoPoint(1, 2), properties = new { name = "first" } } },
                new { id = "u2", type = "UPDATE", featureId = rowId.ToString(CultureInfo.InvariantCulture), feature = new { type = "Feature", geometry = GeoPoint(1, 2), properties = new { name = "second" } } }
            }
        };
        using var ogcContent = JsonContent(ogcBatch);
        using var ogcResp = await fixture.Client.PostAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/batch", ogcContent);
        ((int)ogcResp.StatusCode).Should().BeInRange(400, 499);

        using var grpcChannel = CreateGrpcChannel();
        var grpcClient = new Proto.FeatureService.FeatureServiceClient(grpcChannel);
        var grpcRequest = new Proto.ApplyEditsRequest
        {
            ServiceId = layer.ServiceName,
            LayerId = layer.ServiceLayerIndex,
            RollbackOnFailure = true,
            Updates =
            {
                new Proto.Feature { Id = rowId, Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "first" } } },
                new Proto.Feature { Id = rowId, Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "second" } } }
            }
        };
        Func<Task> grpcCall = async () => await grpcClient.ApplyEditsAsync(grpcRequest, GrpcHeaders());
        await grpcCall.Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.InvalidArgument);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments")]
    public async Task Attachments_CrossLayerAccess_IsIsolated()
    {
        var layerA = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { EnableAttachments = true });
        var layerB = await PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { EnableAttachments = true });
        var rowA = await InsertRowAsync(layerA, "a", SecretValue);
        var rowB = await InsertRowAsync(layerB, "b", SecretValue);
        var attachmentId = await UploadAttachmentAsync(layerA, rowA, "hello-cross-layer");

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
}
