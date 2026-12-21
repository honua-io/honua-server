// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Streaming;

[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed class SourceTableSnapshotTests : IAsyncLifetime
{
    private const int SourceTableLayerId = 0;

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro));
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
        _fixture.MutateV2Graph(graph => graph with
        {
            StorageBindings = [.. graph.StorageBindings.Select(binding => binding.StorageLayerId == SourceTableLayerId
                ? binding with
                {
                    Options = new Dictionary<string, JsonElement>(binding.Options)
                    {
                        [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement("true"),
                        ["attributesColumn"] = JsonSerializer.SerializeToElement(string.Empty)
                    }
                }
                : binding)]
        });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("snapshot")]
    [InlineData("snapshot-then-delta")]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task SnapshotSubscription_LayerPublishedFromSourceTable_IsRefusedBeforeTheStreamOpens(string mode)
    {
        using var response = await SubscribeAsync(mode);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("source table");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task DeltaSubscription_LayerPublishedFromSourceTable_IsAccepted()
    {
        using var response = await SubscribeAsync("delta");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_LayerPublishedFromSourceTable_CannotCompleteABaseline()
    {
        using var document = JsonDocument.Parse(
            await _client.GetStringAsync("/api/v1/streaming/features/capabilities"));

        document.RootElement.GetProperty("data").GetProperty("layers").EnumerateArray()
            .Single(layer => layer.GetProperty("layerId").GetInt32() == SourceTableLayerId)
            .GetProperty("canCompleteBaseline").GetBoolean().Should().BeFalse();
    }

    private async Task<HttpResponseMessage> SubscribeAsync(string mode)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/streaming/features?layers={SourceTableLayerId}&mode={mode}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }
}
