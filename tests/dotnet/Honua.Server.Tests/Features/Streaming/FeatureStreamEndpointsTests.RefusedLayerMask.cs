// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Events;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class FeatureStreamEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_UnscopedAdminStream_WithRefusedFieldMaskLayer_OmitsRefusedLayer()
    {
        var masks = new ResourceRefusingFieldMaskSource(string.Empty);
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFieldMaskSource>(masks)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });
        await fixture.InitializeAsync();
        await SetLayerOneRefusedResourceAsync(fixture, masks);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = fixture.CreateAdminClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream);
        var connected = await ReadNextSseEventAsync(reader, timeout.Token);
        connected.EventName.Should().Be("status");

        await AppendRefusedAndAllowedChangesAsync(fixture, timeout.Token);

        var next = await ReadNextFeatureChangeAsync(reader, timeout.Token);
        next.EventName.Should().Be("feature-change");
        next.Data.GetRawText().Should().Contain("9002");
        next.Data.GetRawText().Should().NotContain("9001");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_ExplicitLayerRefusedByFieldMask_ReturnsForbidden()
    {
        var masks = new ResourceRefusingFieldMaskSource(string.Empty);
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFieldMaskSource>(masks)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });
        await fixture.InitializeAsync();
        await SetLayerOneRefusedResourceAsync(fixture, masks);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = fixture.CreateAdminClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/streaming/features?layers=1");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task AppendRefusedAndAllowedChangesAsync(WebAppFixture fixture, CancellationToken ct)
    {
        await fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 1,
            ObjectId = 9001,
            Operation = "insert",
            Protocol = "rest",
            RequestId = "refused-layer-event",
            PropertiesJson = """{"name":"secret"}"""
        }, ct);
        await fixture.AppendChangeAsync(new FeatureChangeEventRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ObjectId = 9002,
            Operation = "insert",
            Protocol = "rest",
            RequestId = "allowed-layer-event",
            PropertiesJson = """{"name":"visible"}"""
        }, ct);
    }

    private static async Task<SseEvent> ReadNextFeatureChangeAsync(StreamReader reader, CancellationToken ct)
    {
        while (true)
        {
            var evt = await ReadNextSseEventAsync(reader, ct);
            if (evt.EventName == "feature-change")
            {
                return evt;
            }
        }
    }
}
