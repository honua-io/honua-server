// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Configuration;

[Protocol(TestProtocols.Infrastructure)]
public sealed class ConfigurationRuntimeMiddlewareTests
{
    [Theory]
    [InlineData("/healthz/live", StatusCodes.Status204NoContent)]
    [InlineData("/rest/services", StatusCodes.Status503ServiceUnavailable)]
    [Operation(Operations.ContractTesting)]
    public async Task UseSharedConfiguration_UnavailableDatabase_DefersResolutionAndFailsClosed(string path, int expectedStatus)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NpgsqlDataSource>(_ => throw new InvalidOperationException("Database is unavailable."));
        services.AddSingleton<ConfigurationRuntimeRefresh>(_ => throw new InvalidOperationException("Configuration is unavailable."));
        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseSharedConfiguration();
        app.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = path;

        await app.Build()(context);

        context.Response.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    [Operation(Operations.ContractTesting)]
    public async Task UseSharedConfiguration_NoDatabaseRegistration_InvokesNextMiddleware()
    {
        var services = new ServiceCollection();
        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseSharedConfiguration();
        app.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = "/rest/services";

        await app.Build()(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
    }
}
