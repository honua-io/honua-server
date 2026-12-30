// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private string FeatureServerLayerPath => $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}";

    private string FeatureRefreshPath => $"/api/v1/admin/connections/{_connectionId}/layers/{_layerId}/features/refresh";

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Operation(Operations.Metadata)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/validation")]
    public async Task LayerValidation_AfterReadFindsDroppedColumn_ShowsTheRecordedSourceChangeOnce()
    {
        await PublishSourceLayerThenDropPopulationAsync();

        await QueryExpectingSourceChangedAsync();
        var firstDetection = await ReadRecordedSourceChangeAsync();
        await QueryExpectingSourceChangedAsync();

        firstDetection.Should().NotBeNull("the failing read records that the source changed");
        (await ReadRecordedSourceChangeAsync()).Should().Be(firstDetection, "a later failing read keeps the first record");
        using var validation = await GetJsonAsync($"/api/v1/admin/metadata/layers/{_layerId}/validation");
        var sourceChanged = validation.RootElement.GetProperty("data").GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("code").GetString() == "source-changed");
        sourceChanged.GetProperty("severity").GetString().Should().Be("error");
        sourceChanged.GetProperty("actual").GetString().Should().Be("population");
        sourceChanged.GetProperty("message").GetString().Should().Contain("Refresh the layer");
        using (var scope = _fixture.Services.CreateScope())
        {
            var changeLog = scope.ServiceProvider.GetRequiredService<ILayerSourceChangeLog>();
            var listed = await changeLog.ListAsync([_layerId!.Value], CancellationToken.None);
            listed.Should().ContainSingle(item => item.StorageLayerId == _layerId.Value && !item.SourceMissing)
                .Which.Columns.Should().Contain("population");
        }

        await ForgetRecordedSourceChangeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task FeatureRefresh_AfterPublishedColumnDropped_RemovesTheFieldAndClearsTheRecordedChange()
    {
        await PublishSourceLayerThenDropPopulationAsync();
        await QueryExpectingSourceChangedAsync();

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);

        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        (await PublishedFieldTypesAsync()).Keys.Should().Contain("name").And.NotContain("population");
        using var query = await GetJsonAsync($"{FeatureServerLayerPath}/query?where=1%3D1&outFields=*&f=json");
        query.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
        (await ReadRecordedSourceChangeAsync()).Should().BeNull("the refresh resynced the layer");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task FeatureRefresh_AfterColumnTypeChanged_PublishesTheNewType()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Source column type change")));
        (await PublishedFieldTypesAsync())["population"].Should().Be("esriFieldTypeInteger");
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN population TYPE text USING population::text;");

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);

        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        (await PublishedFieldTypesAsync())["population"].Should().Be("esriFieldTypeString");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task FeatureRefresh_AfterTimeColumnDropped_RemovesTheFieldAndTheLayerTime()
    {
        await PublishTemporalSourceThenAddLaterRowAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} DROP COLUMN valid_from;");

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);

        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        (await PublishedFieldTypesAsync()).Keys.Should().NotContain("valid_from");
        (await PublishedTimeInfoAsync()).Should().BeNull("the layer no longer has a time field");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task FeatureRefresh_AfterTimeColumnBecameText_PublishesTextAndDropsTheLayerTime()
    {
        await PublishTemporalSourceThenAddLaterRowAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN valid_from TYPE text USING valid_from::text;");

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);

        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        (await PublishedFieldTypesAsync())["valid_from"].Should().Be("esriFieldTypeString");
        (await PublishedTimeInfoAsync()).Should().BeNull("a text column cannot carry the layer's time");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task FeatureRefresh_AfterSourceTableDropped_FailsClearlyAndKeepsTheRecordedChange()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Source table dropped")));
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE public.{_tableName};");
        await QueryExpectingSourceChangedAsync();

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);

        var payload = await refresh.Content.ReadAsStringAsync();
        refresh.StatusCode.Should().Be(HttpStatusCode.BadRequest, payload);
        payload.Should().Contain($"public.{_tableName}").And.Contain("no longer exists");
        (await ReadRecordedSourceChangeAsync()).Should().NotBeNull("the layer still cannot be read");
        await ForgetRecordedSourceChangeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task FeatureRefresh_FailingAfterTheFieldsResync_KeepsTheRecordedChange()
    {
        await PublishSourceLayerThenDropPopulationAsync();
        await QueryExpectingSourceChangedAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName} DROP CONSTRAINT {_tableName}_pkey;
            INSERT INTO public.{_tableName} (id, name, geom) SELECT id, name, geom FROM public.{_tableName};
            """);

        using var refresh = await _client.PostAsync(FeatureRefreshPath, content: null);

        var payload = await refresh.Content.ReadAsStringAsync();
        refresh.StatusCode.Should().Be(HttpStatusCode.BadRequest, payload);
        (await ReadRecordedSourceChangeAsync()).Should().NotBeNull("the refresh did not finish");
        await ForgetRecordedSourceChangeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayer_SourceTableAlreadyPublished_ConflictPointsAtTheLayerRefresh()
    {
        var request = SourceTablePublishRequest("Source table published twice");
        TrackPublishedLayer(await PublishLayerAsync(request));

        using var body = JsonContent.Create(request, options: _jsonOptions);
        using var repeat = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers", body);

        var payload = await repeat.Content.ReadAsStringAsync();
        repeat.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
        payload.Should().Contain($"Layer {_layerId} already publishes")
            .And.Contain($"/layers/{_layerId}/features/refresh")
            .And.Contain("delete it to publish again");
    }

    private async Task PublishSourceLayerThenDropPopulationAsync()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Source column dropped")));
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} DROP COLUMN population;");
    }

    private async Task QueryExpectingSourceChangedAsync()
    {
        using var response = await _client.GetAsync($"{FeatureServerLayerPath}/query?where=1%3D1&outFields=*&f=json");
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("\"code\":502").And.Contain("Layer Source Changed");
    }

    private async Task<Dictionary<string, string?>> PublishedFieldTypesAsync()
    {
        using var layer = await GetJsonAsync($"{FeatureServerLayerPath}?f=json");
        return layer.RootElement.GetProperty("fields").EnumerateArray()
            .ToDictionary(field => field.GetProperty("name").GetString()!, field => field.GetProperty("type").GetString());
    }

    private async Task<string?> PublishedTimeInfoAsync()
    {
        using var metadata = await GetJsonAsync($"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/metadata");
        return metadata.RootElement.GetProperty("data").TryGetProperty("timeInfo", out var timeInfo)
            && timeInfo.ValueKind == System.Text.Json.JsonValueKind.Object
            ? timeInfo.GetRawText()
            : null;
    }

    private async Task<DateTime?> ReadRecordedSourceChangeAsync()
        => await ExecuteOnRecordedSourceChangeAsync("SELECT detected_at") as DateTime?;

    private Task<object?> ForgetRecordedSourceChangeAsync() => ExecuteOnRecordedSourceChangeAsync("DELETE");

    private async Task<object?> ExecuteOnRecordedSourceChangeAsync(string statement)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"{statement} FROM honua.layer_source_changes WHERE layer_id = @layerId", connection);
        command.Parameters.AddWithValue("layerId", _layerId!.Value);
        return await command.ExecuteScalarAsync();
    }
}
