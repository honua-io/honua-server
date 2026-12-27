// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Security;

public sealed partial class RasterLayerEditTests
{
    private const string ServiceApplyEdits = $"/rest/services/{RasterCatalogFixture.RasterService}/FeatureServer/applyEdits";

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task RasterLayer_TakesNoReplicaUpload()
    {
        using var client = await fixture.EditorAsync();
        await ExpectOnlyTheFeatureLayerChangesAsync(
            Caller.Editor,
            service => CreateReplicaAndUploadAsync(client, service, (Layer: 0, Edits: """[{"id":0,"deletes":[1]}]""")));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ServiceApplyEdits_CallerWithoutWriteAccessToTheRaster_IsForbidden()
    {
        await PublishRasterForEditingAsync();
        fixture.App.MutateV2Graph(static graph => graph with
        {
            Resources =
            [
                .. graph.Resources.Select(static resource => resource.Metadata.Id == RasterCatalogFixture.RasterDataset
                    ? resource with { AccessPolicy = new AccessPolicy { AllowAnonymous = true, AllowedWriteRoles = ["someone-else"] } }
                    : resource),
            ],
        });
        var stored = await fixture.StoredAsync();
        using var client = await fixture.EditorAsync();
        using var edits = ServiceEdits("""[{"id":0,"deletes":[1]}]""");

        using var response = await client.PostAsync(ServiceApplyEdits, edits);

        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, answer);
        ErrorCodeOf(answer).Should().Be(403, answer);
        (await fixture.StoredAsync()).Should().Be(stored, answer);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ServiceApplyEdits_WithARasterLayer_ChangesNoLayer()
    {
        await PublishRasterForEditingAsync();
        fixture.AddFeatureLayerToTheImageService();
        var stored = await fixture.StoredAsync();
        using var client = await fixture.EditorAsync();
        using var bothLayers = ServiceEdits("""[{"id":1,"deletes":[1]},{"id":0,"deletes":[1]}]""");

        using var refused = await client.PostAsync(ServiceApplyEdits, bothLayers);

        var answer = await refused.Content.ReadAsStringAsync();
        ErrorCodeOf(answer).Should().Be(405, answer);
        (await fixture.StoredAsync()).Should().Be(stored, answer);

        using var featureLayer = ServiceEdits("""[{"id":1,"deletes":[1]}]""");
        using var accepted = await client.PostAsync(ServiceApplyEdits, featureLayer);
        (await fixture.StoredAsync()).Should().NotBe(stored, await accepted.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task ReplicaUpload_WithALayerOutsideTheReplica_ChangesNoLayer()
    {
        await PublishRasterForEditingAsync();
        fixture.AddFeatureLayerToTheImageService();
        var stored = await fixture.StoredAsync();
        using var client = await fixture.EditorAsync();

        var answer = await CreateReplicaAndUploadAsync(
            client, RasterCatalogFixture.RasterService, (Layer: 1, Edits: """[{"id":1,"deletes":[1]},{"id":0,"deletes":[1]}]"""));

        ErrorCodeOf(answer).Should().Be(400, answer);
        answer.Should().Contain("not part of this replica");
        (await fixture.StoredAsync()).Should().Be(stored, answer);
    }

    private async Task PublishRasterForEditingAsync()
    {
        await fixture.RestoreAsync();
        fixture.PublishForEditing(_editorWrites);
        fixture.DescribeRasterAsFeatures();
        fixture.PublishRasterAsFeatureLayer();
    }

    private static FormUrlEncodedContent ServiceEdits(string edits)
        => new(new Dictionary<string, string> { ["f"] = "json", ["rollbackOnFailure"] = "true", ["edits"] = edits });

    private static int? ErrorCodeOf(string answer)
    {
        using var body = JsonDocument.Parse(answer);
        return body.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : null;
    }

    private static async Task<string> CreateReplicaAndUploadAsync(HttpClient client, string service, (int Layer, string Edits) upload)
    {
        var created = await PostFormAsync(client, $"/rest/services/{service}/FeatureServer/createReplica", new()
        {
            ["replicaName"] = "upload",
            ["layers"] = $"{upload.Layer}",
            ["syncModel"] = "perReplica",
            ["geometry"] = "-180,-90,180,90",
            ["geometryType"] = "esriGeometryEnvelope",
            ["inSR"] = "4326",
        });
        using var replica = JsonDocument.Parse(created);
        return replica.RootElement.TryGetProperty("replicaID", out var id)
            ? await PostFormAsync(client, $"/rest/services/{service}/FeatureServer/synchronizeReplica", new()
            {
                ["replicaID"] = id.GetString()!,
                ["syncDirection"] = "upload",
                ["edits"] = upload.Edits,
            })
            : created;
    }

    private static async Task<string> PostFormAsync(HttpClient client, string path, Dictionary<string, string> form)
    {
        form["f"] = "json";
        using var content = new FormUrlEncodedContent(form);
        using var response = await client.PostAsync(path, content);
        return await response.Content.ReadAsStringAsync();
    }
}
