// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

// A stream filter follows the feature-query rule: a field hidden from the caller cannot be used
// by a predicate, on either transport, and the refusal matches the one for a field the layer
// does not have (or, for a hidden time field, for a layer that is not time-aware).
public sealed partial class FeatureStreamEndpointsTests
{
    private const string TemporalWindow = "datetime=2023-01-01T00:00:00Z/2023-02-01T00:00:00Z";

    [IntegrationTheory]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData("filter={0}%20%3D%20'x'")]
    [InlineData("filter={0}%20%3D%20'x'%20AND%20zzz%20%3D%20'y'")]
    [InlineData("filter={0}%20%3D%20'x'&mode=bogus")]
    [InlineData("filter={0}%20%3D%20'x'&datetime=garbage")]
    public async Task Sse_FilterOverMaskedField_IsRefusedLikeAMissingField(string valueFilterTemplate)
    {
        var fixture = CreatePolicyRefreshFixture(MaskField("description"));
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            var masked = await ReadSseRefusalAsync(client, string.Format(CultureInfo.InvariantCulture, valueFilterTemplate, "description"));
            var missing = await ReadSseRefusalAsync(client, string.Format(CultureInfo.InvariantCulture, valueFilterTemplate, "no_such_field"));

            masked.Should().Be(missing.Replace("no_such_field", "description", StringComparison.Ordinal));
            masked.Should().NotContainEquivalentOf("mask");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_FilterOverReadableField_WithAnotherFieldMasked_OpensStream()
    {
        var fixture = CreatePolicyRefreshFixture(MaskField("description"));
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await OpenFilteredSseAsync(client, "filter=" + Uri.EscapeDataString("name = 'x'"));

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData(TemporalWindow)]
    [InlineData("datetime=garbage")]
    [InlineData("datetime=../..")]
    public async Task Sse_TemporalFilterOverMaskedField_IsRefusedLikeALayerWithoutTime(string datetime)
    {
        var maskedFixture = CreateTimeAwareFixture(MaskField("timestamp"));
        var timelessFixture = CreateTimelessFixture();
        await maskedFixture.InitializeAsync();
        await timelessFixture.InitializeAsync();
        try
        {
            using var maskedClient = maskedFixture.CreateAdminClient();
            using var timelessClient = timelessFixture.CreateAdminClient();
            var masked = await ReadSseRefusalAsync(maskedClient, datetime);
            var timeless = await ReadSseRefusalAsync(timelessClient, datetime);

            masked.Should().Be(timeless);
            masked.Should().NotContain("timestamp");
        }
        finally
        {
            await maskedFixture.DisposeAsync();
            await timelessFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task WebSocket_SubscribeFilterOverMaskedField_IsRefusedLikeAMissingFieldAndKeepsConnection()
    {
        var fixture = CreatePolicyRefreshFixture(MaskField("description"));
        await fixture.InitializeAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var socket = await ConnectWebSocketAsync(fixture, cts.Token);

            var masked = await SubscribeAndReadRefusalAsync(
                socket, """{"type":"subscribe","subscriptionId":"hidden","layerId":0,"filter":"description = 'x' AND zzz = 'y'"}""", cts.Token);
            var missing = await SubscribeAndReadRefusalAsync(
                socket, """{"type":"subscribe","subscriptionId":"missing","layerId":0,"filter":"no_such_field = 'x' AND zzz = 'y'"}""", cts.Token);
            masked.Should().Be(missing.Replace("no_such_field", "description", StringComparison.Ordinal));
            masked.Should().NotContainEquivalentOf("mask");

            await SendWebSocketJsonAsync(
                socket, """{"type":"subscribe","subscriptionId":"readable","layerId":0,"filter":"name = 'x'"}""", cts.Token);
            (await ReceiveWebSocketJsonAsync(socket, cts.Token)).GetProperty("status").GetString().Should().Be("subscribed");

            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test done", CancellationToken.None);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData("2023-01-01T00:00:00Z/2023-02-01T00:00:00Z")]
    [InlineData("garbage")]
    public async Task WebSocket_TemporalFilterOverMaskedField_IsRefusedLikeALayerWithoutTime(string datetime)
    {
        var maskedFixture = CreateTimeAwareFixture(MaskField("timestamp"));
        var timelessFixture = CreateTimelessFixture();
        await maskedFixture.InitializeAsync();
        await timelessFixture.InitializeAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var subscribe = $$"""{"type":"subscribe","subscriptionId":"timed","layerId":0,"datetime":"{{datetime}}"}""";
            using var maskedSocket = await ConnectWebSocketAsync(maskedFixture, cts.Token);
            using var timelessSocket = await ConnectWebSocketAsync(timelessFixture, cts.Token);

            var masked = await SubscribeAndReadRefusalAsync(maskedSocket, subscribe, cts.Token);
            var timeless = await SubscribeAndReadRefusalAsync(timelessSocket, subscribe, cts.Token);

            masked.Should().Be(timeless);
            masked.Should().NotContain("timestamp");
        }
        finally
        {
            await maskedFixture.DisposeAsync();
            await timelessFixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateTimeAwareFixture(IFieldMaskPolicyStore masks)
        => CreateStreamFixture(BuildStreamMetadataProvider(timeAware: true)).ReplaceService(masks);

    private static WebAppFixture CreateTimelessFixture()
        => CreateStreamFixture(BuildStreamMetadataProvider(timeAware: false));

    private static WebAppFixture CreateStreamFixture(IMetadataV2GraphProvider metadata)
        => new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService(metadata);

    private static async Task<WebSocket> ConnectWebSocketAsync(WebAppFixture fixture, CancellationToken cancellationToken)
    {
        var socket = await fixture.CreateWebSocketClient().ConnectAsync(
            new Uri("ws://localhost/api/v1/streaming/features?clientLabel=masked-filter"), cancellationToken);
        _ = await ReceiveWebSocketJsonAsync(socket, cancellationToken);
        return socket;
    }

    // The refusal as a client sees it: everything but the subscription id the client chose.
    private static async Task<string> SubscribeAndReadRefusalAsync(WebSocket socket, string subscribe, CancellationToken cancellationToken)
    {
        await SendWebSocketJsonAsync(socket, subscribe, cancellationToken);
        var refused = await ReceiveWebSocketJsonAsync(socket, cancellationToken);
        refused.GetProperty("type").GetString().Should().Be("error");
        var fields = refused.EnumerateObject()
            .Where(static property => property.Name != "subscriptionId")
            .Select(static property => $"{property.Name}={property.Value.GetRawText()}");
        return string.Join("\n", fields);
    }

    // The refusal as a client reads it: status, title and detail.
    private static async Task<string> ReadSseRefusalAsync(HttpClient client, string valueFilter)
    {
        using var response = await OpenFilteredSseAsync(client, valueFilter);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var problem = JsonDocument.Parse(body);
        return string.Join(
            "\n",
            (int)response.StatusCode,
            ProblemMember(problem.RootElement, "title"),
            ProblemMember(problem.RootElement, "detail"));
    }

    private static string? ProblemMember(JsonElement problem, string name)
        => problem.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static async Task<HttpResponseMessage> OpenFilteredSseAsync(HttpClient client, string valueFilter)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/streaming/features?layers=0&{valueFilter}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
    }

    private static IFieldMaskPolicyStore MaskField(string attribute)
    {
        var masks = Substitute.For<IFieldMaskPolicyStore>();
        masks.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new FieldMaskPolicy[] { new() { Role = "*", Service = "*", Layer = "*", Attribute = attribute } });
        return masks;
    }
}
