// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Security;

[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed class PublishedLayerStreamScopeTests(PublishedLayerScopeMatrixFixture fixture)
    : IClassFixture<PublishedLayerScopeMatrixFixture>
{
    private const string LaterHiddenRow = "scope-later-hidden";

    [IntegrationTheory]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData(LayerView.Unfiltered)]
    [InlineData(LayerView.Filtered)]
    public async Task Stream_DatasetPublishedWithAndWithoutAFilter_DeliversTheRowsOfTheLayerThatWasAsked(LayerView view)
    {
        var filtered = view == LayerView.Filtered;
        fixture.App.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create"]);
        fixture.ShowLayersToBackgroundWork();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = fixture.App.CreateAdminClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get, fixture.Address("/api/v1/streaming/features?serviceId={service}&layers={layer}&mode=" + (filtered ? "delta" : "snapshot"), view));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        (response.IsSuccessStatusCode ? null : await response.Content.ReadAsStringAsync(timeout.Token)).Should().BeNull();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token), Encoding.UTF8);

        // A stream starts with a snapshot only for a layer without a filter.
        if (filtered)
        {
            await ReadThroughAsync(reader, "subscribed", timeout.Token);
        }
        else
        {
            var snapshot = await ReadThroughAsync(reader, "snapshot-end", timeout.Token);
            snapshot.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
                .And.Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }

        await AddThroughTheUnfilteredLayerAsync(client, LaterHiddenRow, PublishedLayerScopeMatrixFixture.ShownRow);
        var changes = await ReadThroughAsync(reader, PublishedLayerScopeMatrixFixture.ShownRow, timeout.Token);

        changes.Contains(LaterHiddenRow, StringComparison.Ordinal).Should().Be(!filtered);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Stream_StorageNumberOfADatasetWithDifferentLayers_AsksForTheLayer()
    {
        var previous = fixture.LeaveStorageNumberToNoLayer();
        try
        {
            fixture.ShowLayersToBackgroundWork();
            using var client = fixture.App.CreateAdminClient();

            client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");

            using var response = await client.GetAsync("/api/v1/streaming/features?layers=0&mode=delta", HttpCompletionOption.ResponseHeadersRead);

            response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("published as layers with different filters");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
            fixture.ShowLayersToBackgroundWork();
        }
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData("serviceId=test&layers=0")]
    [InlineData("layers=0")]
    public async Task Stream_CallerMayReadOnlyTheOtherLayer_IsRefusedAndTheOtherLayerIsServed(string primaryLayer)
    {
        const string Stream = "/api/v1/streaming/features?mode=delta&";
        fixture.App.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create"]);
        var previous = fixture.ShowOnlyTheFilteredLayerToEveryone();
        try
        {
            fixture.ShowLayersToBackgroundWork();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var visitor = fixture.App.CreateClient();
            visitor.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
            using var admin = fixture.App.CreateAdminClient();

            using var refused = await visitor.GetAsync(Stream + primaryLayer, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            using var served = await visitor.GetAsync(
                Stream + $"serviceId={PublishedLayerScopeMatrixFixture.FilteredService}&layers={PublishedLayerScopeMatrixFixture.FilteredIndex}",
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);

            refused.StatusCode.Should().BeOneOf(
                System.Net.HttpStatusCode.Unauthorized, System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.NotFound);
            served.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

            using var reader = new StreamReader(await served.Content.ReadAsStreamAsync(timeout.Token), Encoding.UTF8);
            await ReadThroughAsync(reader, "subscribed", timeout.Token);
            await AddThroughTheUnfilteredLayerAsync(admin, LaterHiddenRow, PublishedLayerScopeMatrixFixture.ShownRow);
            var changes = await ReadThroughAsync(reader, PublishedLayerScopeMatrixFixture.ShownRow, timeout.Token);
            changes.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
                .And.NotContain(LaterHiddenRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
            fixture.ShowLayersToBackgroundWork();
        }
    }

    private static async Task<string> ReadThroughAsync(StreamReader reader, string marker, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        try
        {
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                text.AppendLine(line);
                if (line.Contains(marker, StringComparison.Ordinal))
                {
                    return text.ToString();
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException($"Nothing holding '{marker}' arrived: {text}", exception);
        }

        throw new EndOfStreamException($"The stream ended before '{marker}': {text}");
    }

    private static async Task AddThroughTheUnfilteredLayerAsync(HttpClient client, params string[] names)
    {
        foreach (var name in names)
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["adds"] = JsonSerializer.Serialize(new[] { new { attributes = new { name } } }),
            });
            using var response = await client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0/applyEdits", content);
            (await response.Content.ReadAsStringAsync()).Should().Contain("\"success\":true");
        }
    }
}
