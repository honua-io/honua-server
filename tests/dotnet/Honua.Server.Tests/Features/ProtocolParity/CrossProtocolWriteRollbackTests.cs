// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Grpc.Core;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.FeatureServer, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class CrossProtocolWriteRollbackTests(ProtocolParityFixture fixture)
{
    private readonly ProbeLayerHarness _harness = new(fixture);
    private readonly ProbeProtocolClient _client = new(fixture);

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /odata/$batch")]
    public async Task ODataAtomicChangeSet_WhenDatabaseRollsBackLaterUpdate_ReportsNoCommittedStatuses()
    {
        var layer = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { AddRejectConstraint = true });
        var targetId = await _harness.InsertRowAsync(layer, "existing", ProbeLayerHarness.SecretValue);
        var createdName = "rolled-back-" + Guid.NewGuid().ToString("N")[..8];
        var batchBody = BuildODataAtomicRollbackBody(layer.StorageLayerId, targetId, createdName);

        using var batchContent = ProbeProtocolClient.JsonContent(batchBody);
        using var response = await fixture.Client.PostAsync("/odata/$batch", batchContent);
        var payload = await response.Content.ReadAsStringAsync();

        (await _harness.CountByNameAsync(layer, createdName)).Should().Be(0, "the atomic changeset must roll back the earlier POST in Postgres");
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
        var layer = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"], new ProbeLayerOptions { AddRejectConstraint = true });
        var targetId = await _harness.InsertRowAsync(layer, "seed", ProbeLayerHarness.SecretValue);
        var tag = Guid.NewGuid().ToString("N")[..6];

        await AssertFeatureServerRollbackAsync(layer, targetId, $"fs-{tag}");
        await AssertWfsRollbackAsync(layer, targetId, $"wfs-{tag}");
        await AssertOgcBatchRollbackAsync(layer, targetId, $"ogc-{tag}");
        await AssertGrpcRollbackAsync(layer, targetId, $"grpc-{tag}");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task DuplicateUpdateTargetInSingleBatch_IsRejectedCleanly()
    {
        var layer = await _harness.PublishProbeLayerAsync(["Query", "Create", "Update", "Delete"]);
        var rowId = await _harness.InsertRowAsync(layer, "seed", ProbeLayerHarness.SecretValue);

        var ogcBatch = new
        {
            operations = new object[]
            {
                new { id = "u1", type = "UPDATE", featureId = rowId.ToString(CultureInfo.InvariantCulture), feature = new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(1, 2), properties = new { name = "first" } } },
                new { id = "u2", type = "UPDATE", featureId = rowId.ToString(CultureInfo.InvariantCulture), feature = new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(1, 2), properties = new { name = "second" } } }
            }
        };
        using var ogcContent = ProbeProtocolClient.JsonContent(ogcBatch);
        using var ogcResp = await fixture.Client.PostAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/batch", ogcContent);
        ((int)ogcResp.StatusCode).Should().BeInRange(400, 499);

        using var grpcChannel = _client.CreateGrpcChannel();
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
        Func<Task> grpcCall = async () => await grpcClient.ApplyEditsAsync(grpcRequest, _client.GrpcHeaders());
        await grpcCall.Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.InvalidArgument);
    }

    private async Task AssertFeatureServerRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        var request = $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits";
        var rbBody = await _client.SendFeatureServerBatchAsync(request, (layer.IdField, targetId), ($"{namePrefix}-rb", "true"));
        using (var rbDoc = JsonDocument.Parse(rbBody))
        {
            rbDoc.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeFalse(rbBody);
            rbDoc.RootElement.GetProperty("addResults")[0].GetProperty("success").GetBoolean().Should().BeFalse(rbBody);
        }
        (await _harness.CountByNameAsync(layer, $"{namePrefix}-rb")).Should().Be(0, "FeatureServer rollbackOnFailure=true must roll back");

        var partialBody = await _client.SendFeatureServerBatchAsync(request, (layer.IdField, targetId), ($"{namePrefix}-no", "false"));
        using (var partialDoc = JsonDocument.Parse(partialBody))
        {
            partialDoc.RootElement.GetProperty("addResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(partialBody);
            partialDoc.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeFalse(partialBody);
        }
        (await _harness.CountByNameAsync(layer, $"{namePrefix}-no")).Should().Be(1, "FeatureServer rollbackOnFailure=false must commit valid add");
    }

    private async Task AssertWfsRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        var type = await _client.ReadWfsTypeAsync(layer);
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{targetId}";
        var rb = await _client.SendWfsBatchAsync(type, (rid, $"{namePrefix}-rb"), "true");
        rb.Status.Should().BeGreaterThanOrEqualTo(400);
        (await _harness.CountByNameAsync(layer, $"{namePrefix}-rb")).Should().Be(0);

        var partial = await _client.SendWfsBatchAsync(type, (rid, $"{namePrefix}-no"), "false");
        partial.Status.Should().Be(200);
        (await _harness.CountByNameAsync(layer, $"{namePrefix}-no")).Should().Be(1);
    }

    private async Task AssertOgcBatchRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        var batch = new
        {
            operations = new object[]
            {
                new { id = "c1", type = "CREATE", feature = new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(3, 4), properties = new { name = namePrefix, note = "ok" } } },
                new { id = "u1", type = "UPDATE", featureId = targetId.ToString(CultureInfo.InvariantCulture), feature = new { type = "Feature", geometry = ProbeProtocolClient.GeoPoint(3, 4), properties = new { name = "seed", note = ProbeLayerHarness.RejectedNote } } }
            }
        };
        using var batchContent = ProbeProtocolClient.JsonContent(batch);
        using var resp = await fixture.Client.PostAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/batch", batchContent);
        ((int)resp.StatusCode).Should().BeGreaterThanOrEqualTo(400);
        (await _harness.CountByNameAsync(layer, namePrefix)).Should().Be(0);
    }

    private async Task AssertGrpcRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        using var channel = _client.CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var headers = _client.GrpcHeaders();

        var rbReq = ProbeProtocolClient.BuildGrpcMixedRequest(layer, targetId, ($"{namePrefix}-rb", true));
        var rbResp = await client.ApplyEditsAsync(rbReq, headers);
        rbResp.UpdateResults[0].Success.Should().BeFalse();
        (await _harness.CountByNameAsync(layer, $"{namePrefix}-rb")).Should().Be(0);

        var partialReq = ProbeProtocolClient.BuildGrpcMixedRequest(layer, targetId, ($"{namePrefix}-no", false));
        var partialResp = await client.ApplyEditsAsync(partialReq, headers);
        partialResp.AddResults[0].Success.Should().BeTrue();
        partialResp.UpdateResults[0].Success.Should().BeFalse();
        (await _harness.CountByNameAsync(layer, $"{namePrefix}-no")).Should().Be(1);
    }

    private static object BuildODataAtomicRollbackBody(int storageLayerId, long targetId, string createdName)
        => new
        {
            requests = new object[]
            {
                new
                {
                    id = "c1",
                    method = "POST",
                    url = $"Layers({storageLayerId})/Features",
                    atomicityGroup = "g1",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                    body = new { Geometry = ProbeProtocolClient.GeoPoint(10, 20), Attributes = new { name = createdName, note = "ok" } }
                },
                new
                {
                    id = "u1",
                    method = "PATCH",
                    url = $"Features(LayerId={storageLayerId},ObjectId={targetId})",
                    atomicityGroup = "g1",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                    body = new { Attributes = new { note = ProbeLayerHarness.RejectedNote } }
                }
            }
        };
}
