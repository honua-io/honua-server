// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.WebSockets;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Events;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class FeatureStreamEndpointsTests
{
    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(-1)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_FilterOnANumber_DeliversOnlyTheChangeThatHoldsIt(int number)
    {
        await StartDefaultApplicationAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        using var response = await OpenSseAsync($"layers=0&filter={Uri.EscapeDataString($"population = {number}")}", cts.Token);
        await ShouldBeOpenAsync(response, cts.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        (await ReadNextSseEventAsync(reader, cts.Token)).EventName.Should().Be("status");

        await PublishPopulationAsync(2, cts.Token);
        var matching = await PublishPopulationAsync(number, cts.Token);

        (await ReadNextChangeIdAsync(reader, cts.Token)).Should().Be(matching.EventId);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(-1)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_SubscribeWithAFilterOnANumber_IsAccepted(int number)
    {
        await StartDefaultApplicationAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var ws = await _fixture.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost/api/v1/streaming/features"), cts.Token);
        _ = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        await SendWebSocketJsonAsync(
            ws, $$"""{"type":"subscribe","subscriptionId":"by-number","layerId":0,"filter":"population = {{number}}"}""", cts.Token);
        var answer = await ReceiveWebSocketJsonAsync(ws, cts.Token);

        answer.GetProperty("type").GetString().Should().Be("status", answer.GetRawText());
        answer.GetProperty("status").GetString().Should().Be("subscribed");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
    }

    [IntegrationTheory]
    [InlineData(MetadataV2PermanentFilterLanguages.GeoServicesSql, 1)]
    [InlineData(MetadataV2PermanentFilterLanguages.GeoServicesSql, -1)]
    [InlineData(MetadataV2PermanentFilterLanguages.Cql2Text, 1)]
    [InlineData(MetadataV2PermanentFilterLanguages.Cql2Text, -1)]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_LayerWhoseSavedFilterHoldsANumber_CanBeStreamed(string language, int number)
    {
        await StartDefaultApplicationAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            permanentFilter: new MetadataV2PermanentFilter { Expression = $"population = {number}", Language = language });
        try
        {
            using var response = await OpenSseAsync("layers=0", cts.Token);

            await ShouldBeOpenAsync(response, cts.Token);
        }
        finally
        {
            _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearPermanentFilter: true);
        }
    }

    private async Task<HttpResponseMessage> OpenSseAsync(string query, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/streaming/features?{query}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static async Task ShouldBeOpenAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // An open stream has no end to read to, so only a refusal's body is read.
        var refusal = response.StatusCode == HttpStatusCode.OK ? string.Empty : await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, refusal);
    }

    private Task<FeatureChangeEvent> PublishPopulationAsync(int population, CancellationToken cancellationToken)
        => _fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ObjectId = 1,
            Operation = "create",
            Protocol = "rest",
            RequestId = $"req-{Guid.NewGuid():N}",
            PropertiesJson = $$"""{"population":{{population}}}""",
        }, cancellationToken);

    private static async Task<string?> ReadNextChangeIdAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (true)
        {
            var sseEvent = await ReadNextSseEventAsync(reader, cancellationToken);
            if (sseEvent.EventName == "feature-change")
            {
                return sseEvent.Data.GetProperty("eventId").GetString();
            }
        }
    }
}
