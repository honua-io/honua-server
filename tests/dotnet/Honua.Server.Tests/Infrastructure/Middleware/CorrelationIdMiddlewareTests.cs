// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[Collection("Database")]
[Protocol(TestProtocols.Health)]
[Operation(Operations.HealthCheck)]
// Every case sends its own request headers to the shared default host and reads the response
// headers, so one host serves them all.
public sealed class CorrelationIdMiddlewareTests : IClassFixture<WebAppFixture>
{
    private readonly ITestOutputHelper _output;
    private readonly WebAppFixture _fixture;

    public CorrelationIdMiddlewareTests(WebAppFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task CorrelationIdMiddleware_WithClientProvidedId_ReturnsClientId()
    {
        // Arrange
        const string clientCorrelationId = "client-12345-abcde";

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        request.Headers.Add("X-Correlation-ID", clientCorrelationId);
        var response = await _fixture.Client.SendAsync(request);

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));
        Assert.Equal(clientCorrelationId, values.First());
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task CorrelationIdMiddleware_WithoutClientId_GeneratesCorrelationId()
    {
        // Act
        var response = await _fixture.Client.GetAsync("/healthz/live");

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));

        var correlationId = values.First();
        Assert.NotNull(correlationId);
        Assert.NotEmpty(correlationId);

        // Should be a valid GUID format or Activity ID format
        Assert.True(Guid.TryParse(correlationId, out _) || correlationId.Contains('-'));
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task CorrelationIdMiddleware_WithInvalidClientId_GeneratesNewId()
    {
        // Arrange - client ID with Unicode control characters (non-printable)
        // Using backspace (U+0008) and form feed (U+000C) which are control characters
        // but can be included in HTTP headers
        var invalidClientId = "invalid\u0008with\u000Ccontrol";

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        request.Headers.Add("X-Correlation-ID", invalidClientId);
        var response = await _fixture.Client.SendAsync(request);

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));

        var correlationId = values.First();
        Assert.NotEqual(invalidClientId, correlationId);
        Assert.DoesNotContain('\u0008', correlationId);
        Assert.DoesNotContain('\u000C', correlationId);
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task CorrelationIdMiddleware_WithEmptyClientId_GeneratesNewId()
    {
        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        request.Headers.Add("X-Correlation-ID", "   "); // Empty/whitespace
        var response = await _fixture.Client.SendAsync(request);

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));

        var correlationId = values.First();
        Assert.NotEqual("   ", correlationId);
        Assert.NotNull(correlationId);
        Assert.NotEmpty(correlationId.Trim());
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task CorrelationIdMiddleware_WithTooLongClientId_GeneratesNewId()
    {
        // Arrange - client ID exceeding 128 character limit
        var tooLongClientId = new string('x', 150);

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        request.Headers.Add("X-Correlation-ID", tooLongClientId);
        var response = await _fixture.Client.SendAsync(request);

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));

        var correlationId = values.First();
        Assert.NotEqual(tooLongClientId, correlationId);
        Assert.True(correlationId.Length <= 128);
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    public async Task CorrelationIdMiddleware_MultipleRequests_GeneratesDifferentIds()
    {
        // Act - make multiple requests without client correlation IDs
        var responses = await Task.WhenAll(
            _fixture.Client.GetAsync("/healthz/live"),
            _fixture.Client.GetAsync("/healthz/live"),
            _fixture.Client.GetAsync("/healthz/live")
        );

        // Assert
        var correlationIds = responses.Select(response =>
        {
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));
            return values.First();
        }).ToList();

        // Each request should have a unique correlation ID
        Assert.Equal(3, correlationIds.Distinct().Count());
        Assert.All(correlationIds, id =>
        {
            Assert.NotNull(id);
            Assert.NotEmpty(id);
        });
    }

    [IntegrationTest]
    [Endpoint("GET /healthz/live")]
    [Endpoint("GET /healthz/ready")]
    public async Task CorrelationIdMiddleware_HealthEndpoints_AlwaysIncludeCorrelationId()
    {
        // Act & Assert - test both health endpoints
        var endpoints = new[] { "/healthz/live", "/healthz/ready" };

        foreach (var endpoint in endpoints)
        {
            _output.WriteLine($"Testing correlation ID on {endpoint}");

            var response = await _fixture.Client.GetAsync(endpoint);
            response.EnsureSuccessStatusCode();

            Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values),
                $"Correlation ID header missing from {endpoint}");

            var correlationId = values.First();
            Assert.NotNull(correlationId);
            Assert.NotEmpty(correlationId);

            _output.WriteLine($"Correlation ID for {endpoint}: {correlationId}");
        }
    }

    [Theory]
    [InlineData("simple-correlation-id")]
    [InlineData("prefix-12345-67890-suffix")]
    [InlineData("UUID-LIKE-aBc123DeF456")]
    [InlineData("trace-span-activity-id")]
    public async Task CorrelationIdMiddleware_ValidClientIds_AcceptsValidFormats(string clientCorrelationId)
    {
        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz/live");
        request.Headers.Add("X-Correlation-ID", clientCorrelationId);
        var response = await _fixture.Client.SendAsync(request);

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Correlation-ID", out var values));
        Assert.Equal(clientCorrelationId, values.First());
    }

    [UnitTest]
    public async Task CorrelationIdMiddleware_IntegrationWithOpenTelemetry_WorksWithActivity()
    {
        using var activity = new Activity("TestActivity");
        activity.Start();
        Assert.NotNull(activity.Id);

        var findingsOptions = Substitute.For<IOptionsMonitor<OpsFindingsOptions>>();
        findingsOptions.CurrentValue.Returns(new OpsFindingsOptions());
        string? traceIdentifierInNext = null;
        string? tagInNext = null;
        string? baggageInNext = null;

        var middleware = new CorrelationIdMiddleware(
            ctx =>
            {
                traceIdentifierInNext = ctx.TraceIdentifier;
                tagInNext = activity.GetTagItem(HonuaTelemetry.Tags.CorrelationId)?.ToString();
                baggageInNext = activity.GetBaggageItem("correlation.id");
                return Task.CompletedTask;
            },
            NullLogger<CorrelationIdMiddleware>.Instance,
            findingsOptions);

        var context = new DefaultHttpContext();
        context.Request.Path = "/healthz/live";

        await middleware.InvokeAsync(context);

        var correlationId = context.Response.Headers["X-Correlation-ID"].ToString();
        Assert.Equal(activity.Id, correlationId);
        Assert.Equal(activity.Id, context.TraceIdentifier);
        Assert.Equal(activity.Id, traceIdentifierInNext);
        Assert.Equal(activity.Id, tagInNext);
        Assert.Equal(activity.Id, baggageInNext);
        Assert.Equal(activity.Id, activity.GetTagItem(HonuaTelemetry.Tags.CorrelationId)?.ToString());
        Assert.Equal(activity.Id, activity.GetBaggageItem("correlation.id"));
    }
}
