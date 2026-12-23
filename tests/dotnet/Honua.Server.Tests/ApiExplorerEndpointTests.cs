// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.Infrastructure)]
[Collection("Database.CoreEndpoints")]
public sealed class ApiExplorerEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = CreateFixture([]);

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /docs")]
    public async Task Docs_WhenEnabled_ReturnsHtmlPage()
    {
        // Act
        var response = await _fixture.Client.GetAsync("/docs");

        // Assert
        response.Be200Ok();
        var contentType = response.Content.Headers.ContentType?.MediaType
            ?? throw new InvalidOperationException("Expected a response content type.");
        contentType.Should().Be("text/html");

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Honua API Explorer");
        content.Should().NotContain("edr/openapi.json", "the EDR surface is off by default and its definition returns 404");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /docs")]
    public async Task Docs_WhenEdrIsEnabled_ListsEdrApiDefinition()
    {
        var fixture = CreateFixture(["serve.ogc-api-edr"]);
        try
        {
            await fixture.InitializeAsync();
            (await fixture.Client.GetStringAsync("/docs")).Should().Contain("edr/openapi.json");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // appsettings.Test.json enables every Preview capability; production enables none.
    private static WebAppFixture CreateFixture(IEnumerable<string> enabledCapabilities) => new WebAppFixture()
        .ConfigureWebHost(builder => builder
            .UseSetting("HONUA_SERVE_API_DOCS", "true")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                enabledCapabilities
                    .Select(id => KeyValuePair.Create<string, string?>($"Capabilities:Experimental:{id}:Enabled", "true"))
                    .Append(KeyValuePair.Create<string, string?>("Capabilities:Experimental:Enabled", "false")))));
}
