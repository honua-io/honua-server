// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

public sealed class RestErrorEnvelopeMiddlewareTests
{
    [Theory]
    [global::Xunit.Trait("Tier", "Fast")]
    [InlineData("/rest/services/demo/MapServer/WMS")]
    [InlineData("/rest/services/planning/demo/MapServer/WMS")]
    public async Task WrongMethodOnWmsAddress_PreservesBare405ForRootAndFolderPaths(string path)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseGeoServicesFolderPaths();
        app.UseGeoServicesPublicPaths();
        app.UseRestErrorEnvelope();
        app.Run(static context =>
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "GET";
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        await app.Build()(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        context.Response.Headers.Allow.ToString().Should().Be("GET");
        context.Response.Body.Length.Should().Be(0);
    }
}
