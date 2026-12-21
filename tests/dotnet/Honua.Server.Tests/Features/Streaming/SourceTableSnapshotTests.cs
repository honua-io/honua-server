// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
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
    private const int SqlViewLayerId = 1;

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro));
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
        _fixture.MutateV2Graph(graph => graph with
        {
            StorageBindings = [.. graph.StorageBindings.Select(binding => binding.StorageLayerId switch
            {
                SourceTableLayerId => binding with
                {
                    Options = new Dictionary<string, JsonElement>(binding.Options)
                    {
                        [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement("true"),
                        ["attributesColumn"] = JsonSerializer.SerializeToElement(string.Empty)
                    }
                },
                SqlViewLayerId => binding with { StorageType = MetadataV2StorageType.SqlView },
                _ => binding
            })]
        });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("snapshot", SourceTableLayerId)]
    [InlineData("snapshot-then-delta", SourceTableLayerId)]
    [InlineData("snapshot", SqlViewLayerId)]
    [InlineData("snapshot-then-delta", SqlViewLayerId)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task SnapshotSubscription_LayerPublishedFromOwnSource_IsRefusedBeforeTheStreamOpens(string mode, int layerId)
    {
        using var response = await SubscribeAsync(mode, layerId);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not in the change log");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task DeltaSubscription_LayerPublishedFromSourceTable_IsAccepted()
    {
        using var response = await SubscribeAsync("delta", SourceTableLayerId);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTheory]
    [InlineData(SourceTableLayerId)]
    [InlineData(SqlViewLayerId)]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_LayerPublishedFromOwnSource_CannotCompleteABaseline(int layerId)
    {
        using var document = JsonDocument.Parse(
            await _client.GetStringAsync("/api/v1/streaming/features/capabilities"));

        document.RootElement.GetProperty("data").GetProperty("layers").EnumerateArray()
            .Single(layer => layer.GetProperty("layerId").GetInt32() == layerId)
            .GetProperty("canCompleteBaseline").GetBoolean().Should().BeFalse();
    }

    private async Task<HttpResponseMessage> SubscribeAsync(string mode, int layerId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/streaming/features?layers={layerId}&mode={mode}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }
}
