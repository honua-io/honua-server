// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Infrastructure.Middleware;

// Runs over a real socket: the in-memory test server never resets a connection with an unread body.
[global::Xunit.Trait("Tier", "Fast")]
public sealed class OversizedPayloadRejectionTests
{
    private const long Ceiling = 64 * 1024;

    [UnitTest]
    public async Task OverCeilingUpload_StockHttpClient_ReceivesThe413AndItsMessage()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = ServerAddress(app) };

        using var body = new ByteArrayContent(new byte[4 * 1024 * 1024]);
        using var response = await client.PostAsync("/upload", body);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Headers.ConnectionClose.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().Contain($"Maximum payload size is {Ceiling:N0} bytes");
    }

    [UnitTest]
    public async Task OverCeilingUpload_ExpectContinue_IsAnsweredBeforeTheBodyIsSent()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = ServerAddress(app) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/upload")
        {
            Content = new ByteArrayContent(new byte[64 * 1024 * 1024]),
        };
        request.Headers.ExpectContinue = true;

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.Configure<LimitsOptions>(limits => limits.Edits.MaxPayloadSize = Ceiling);
        var app = builder.Build();
        app.UseMiddleware<LimitsEnforcementMiddleware>();
        app.MapPost("/upload", static context => context.Request.Body.CopyToAsync(Stream.Null));
        await app.StartAsync();
        return app;
    }

    private static Uri ServerAddress(WebApplication app)
        => new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
}
