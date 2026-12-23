// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

// Every operation of a protocol refuses a layer withdrawn from it, for rows it served before.
[Collection("Database")]
public sealed class LayerDisabledProtocolOperationTests : IAsyncLifetime
{
    private const string Name = "withdrawn-row";
    private const string EditedName = "edited";
    private readonly PublishedLayerReadFixture _fixture = new();
    private long _objectId;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.App.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer => layer with { PermanentFilter = null })],
        });
        _fixture.App.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);
        _objectId = await _fixture.InsertAsync(WebAppFixture.TestLayerId, -122.75, new() { ["name"] = Name });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task GrpcQuery_ProtocolDisabledOnLayer_IsRefused()
    {
        using var client = new FeatureServiceGrpcClient(_fixture.App);
        var request = new Proto.QueryFeaturesRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = 0, ObjectIds = { _objectId } };
        (await client.Service.QueryFeaturesAsync(request, client.Headers)).Features.Should().ContainSingle();

        WithdrawLayer(ServiceProtocols.Grpc);

        await FluentActions.Awaiting(() => client.Service.QueryFeaturesAsync(request, client.Headers).ResponseAsync)
            .Should().ThrowAsync<RpcException>();
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    [InlineData(ServiceProtocols.OData, EditedName)]
    [InlineData(ServiceProtocols.Grpc, Name)]
    public async Task GrpcEdit_OneProtocolDisabledOnLayer_EditsThroughTheOthersOnly(string withdrawn, string expectedName)
    {
        using var client = new FeatureServiceGrpcClient(_fixture.App);
        WithdrawLayer(withdrawn);

        var edit = new Proto.Feature { Id = _objectId, Attributes = { ["name"] = new Proto.AttributeValue { StringValue = EditedName } } };
        var request = new Proto.ApplyEditsRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = 0, Updates = { edit } };
        var refused = await Record.ExceptionAsync(() => client.Service.ApplyEditsAsync(request, client.Headers).ResponseAsync);

        (refused is RpcException).Should().Be(expectedName == Name, refused?.Message);
        (await _fixture.ReadNameAsync(_objectId)).Should().Be(expectedName);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.ODataV4)]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    [InlineData(ServiceProtocols.Grpc, EditedName)]
    [InlineData(ServiceProtocols.OData, Name)]
    public async Task ODataEdit_OneProtocolDisabledOnLayer_EditsThroughTheOthersOnly(string withdrawn, string expectedName)
    {
        WithdrawLayer(withdrawn);

        using var response = await _fixture.App.Client.PatchAsJsonAsync(
            $"/odata/Features(LayerId=0,ObjectId={_objectId})", new { Attributes = new { name = EditedName } });

        response.IsSuccessStatusCode.Should().Be(expectedName == EditedName, await response.Content.ReadAsStringAsync());
        (await _fixture.ReadNameAsync(_objectId)).Should().Be(expectedName);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.ODataV4)]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})?$search")]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    [Endpoint("GET /odata/Features?$search")]
    [InlineData("/odata/Features(0)?$search=withdrawn-row")]
    [InlineData("/odata/Features(0)/$search?$search=withdrawn-row")]
    [InlineData("/odata/Features?$search=withdrawn-row&$filter=LayerId eq 0")]
    public async Task ODataSearch_ProtocolDisabledOnLayer_FindsNoRowOfTheLayer(string url)
    {
        (await _fixture.App.Client.GetStringAsync(url)).Should().Contain($"\"{Name}\"");

        WithdrawLayer(ServiceProtocols.OData);

        using var response = await _fixture.App.Client.GetAsync(url);
        (await response.Content.ReadAsStringAsync()).Should().NotContain($"\"{Name}\"");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_ProtocolDisabledOnLayer_HoldsNoRowOfTheLayer()
    {
        (await CreateReplicaAsync("before")).Should().Contain(Name);

        WithdrawLayer(ServiceProtocols.FeatureServer);

        (await CreateReplicaAsync("after")).Should().NotContain(Name);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.PrintingTools)]
    [Operation(Operations.Print)]
    [Endpoint("POST /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/execute")]
    public async Task Print_ProtocolDisabledOnLayer_DrawsNoRowOfTheLayer()
    {
        (await PrintAsync()).Should().BeGreaterThan(0);

        WithdrawLayer(ServiceProtocols.MapServer);

        (await PrintAsync()).Should().Be(0);
    }

    private async Task<string> CreateReplicaAsync(string name)
    {
        using var response = await _fixture.App.Client.PostAsJsonAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            new { replicaName = name, layers = "0,1", syncModel = "perReplica", f = "json" });
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<int> PrintAsync()
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Web_Map_as_JSON"] = JsonSerializer.Serialize(new
            {
                mapOptions = new { extent = new { xmin = -123, ymin = 37, xmax = -122, ymax = 38, spatialReference = new { wkid = 4326 } } },
                operationalLayers = new[] { new { url = $"https://host/rest/services/{WebAppFixture.TestServiceId}/MapServer/0" } },
                exportOptions = new { dpi = 96, outputSize = new[] { 200, 200 } },
            }),
            ["Format"] = "PNG32",
            ["Layout_Template"] = "MAP_ONLY",
        });
        using var response = await _fixture.App.Client.PostAsync(
            "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task/execute", form);
        return response.Content.Headers.ContentType?.MediaType == "image/png"
            ? DrawnPixels.Count(await response.Content.ReadAsByteArrayAsync())
            : 0;
    }

    private void WithdrawLayer(string protocol)
        => _fixture.App.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(layer => layer.LayerIndex == WebAppFixture.TestLayerId
                ? layer with { DisabledProtocols = [protocol] }
                : layer)],
        });
}
