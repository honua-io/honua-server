// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Monitoring;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.ErrorHandling)]
public sealed class RecentErrorsEndpointTests
{
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/errors")]
    public async Task RecentErrorsEndpoint_RedactsSensitiveInfo()
    {
        using var factory = CreateFactory(capacity: 5);
        using var scope = factory.Services.CreateScope();
        var buffer = scope.ServiceProvider.GetRequiredService<RecentErrorBuffer>();

        var context = CreateContext("/api/v1/tiles", "trace-sensitive");
        var message = "User test@example.com password=SuperSecret token=abc123 bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9";
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status500InternalServerError,
            "Internal Server Error",
            message);

        buffer.Record(context, errorResponse);

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/v1/admin/observability/errors");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<RecentErrorsResponse>(payload, _jsonOptions);

        result.Should().NotBeNull();
        result!.Errors.Should().HaveCount(1);
        result.InstanceId.Should().NotBeNullOrWhiteSpace();

        var entry = result.Errors.Single();
        entry.CorrelationId.Should().Be("trace-sensitive");
        entry.Path.Should().Be("/api/v1/tiles");
        entry.Message.Should().NotContain("test@example.com");
        entry.Message.Should().NotContain("SuperSecret");
        entry.Message.Should().NotContain("abc123");
        entry.Message.Should().NotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9");
        entry.Message.Should().Contain("bearer ***");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/errors")]
    public async Task RecentErrorsEndpoint_RedactsAuthorizationHeader()
    {
        using var factory = CreateFactory(capacity: 5);
        using var scope = factory.Services.CreateScope();
        var buffer = scope.ServiceProvider.GetRequiredService<RecentErrorBuffer>();

        var context = CreateContext("/api/v1/tiles", "trace-auth");
        var message = "Upstream rejected Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig and Authorization=Basic dXNlcjpwYXNz";
        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status500InternalServerError,
            "Internal Server Error",
            message);

        buffer.Record(context, errorResponse);

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/v1/admin/observability/errors");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<RecentErrorsResponse>(payload, _jsonOptions);

        result.Should().NotBeNull();
        var entry = result!.Errors.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");
        entry.Message.Should().NotContain("dXNlcjpwYXNz");
        entry.Message.Should().Contain("Authorization:***");
        entry.Message.Should().Contain("Authorization=***");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/errors")]
    public async Task RecentErrorsEndpoint_RecordsClientErrorsWhenExplicitlyRequested()
    {
        using var factory = CreateFactory(capacity: 5);
        using var scope = factory.Services.CreateScope();
        var buffer = scope.ServiceProvider.GetRequiredService<RecentErrorBuffer>();

        var context = CreateContext("/rest/services/test/MapServer/WMS", "trace-client-error");
        buffer.RecordOgcException(
            context,
            new StandardErrorResponse(StatusCodes.Status400BadRequest, "Bad Request", "WMS invalid BBOX"));

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/v1/admin/observability/errors");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<RecentErrorsResponse>(payload, _jsonOptions);

        result.Should().NotBeNull();
        result!.Errors.Should().ContainSingle();
        result.InstanceId.Should().NotBeNullOrWhiteSpace();
        result.Errors[0].StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        result.Errors[0].Path.Should().Be("/rest/services/test/MapServer/WMS");
        result.Errors[0].Message.Should().Contain("WMS invalid BBOX");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/errors")]
    public async Task RecentErrorsEndpoint_CapsBuffer()
    {
        using var factory = CreateFactory(capacity: 2);
        using var scope = factory.Services.CreateScope();
        var buffer = scope.ServiceProvider.GetRequiredService<RecentErrorBuffer>();

        buffer.Record(CreateContext("/api/v1/a", "trace-1"), CreateError());
        buffer.Record(CreateContext("/api/v1/b", "trace-2"), CreateError());
        buffer.Record(CreateContext("/api/v1/c", "trace-3"), CreateError());

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/v1/admin/observability/errors");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<RecentErrorsResponse>(payload, _jsonOptions);

        result.Should().NotBeNull();
        result!.Capacity.Should().Be(2);
        result.InstanceId.Should().NotBeNullOrWhiteSpace();
        result.Errors.Should().HaveCount(2);
        result.Errors[0].CorrelationId.Should().Be("trace-3");
        result.Errors[1].CorrelationId.Should().Be("trace-2");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/telemetry")]
    public async Task TelemetryStatusEndpoint_ReturnsStatusPayload()
    {
        using var factory = CreateFactory(capacity: 5);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/admin/observability/telemetry");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("tracingEnabled");
        payload.Should().Contain("otlpConfigured");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/telemetry")]
    public async Task UnhandledEndpointException_IsRecordedWithItsRouteTemplate()
    {
        var tracing = new SwitchableTracingOptions();
        using var factory = CreateFactory(capacity: 5).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IOptions<TracingOptions>>(tracing)));
        using var client = factory.CreateClient();
        tracing.Fails = true;

        var response = await client.GetAsync("/api/v1/admin/observability/telemetry");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var entry = factory.Services.GetRequiredService<RecentErrorBuffer>().Snapshot().Should().ContainSingle().Subject;
        entry.RouteTemplate.Should().Be("/api/v{version:apiVersion}/admin/observability/telemetry");
        entry.ErrorType.Should().Be(nameof(InvalidDataException));
    }

    private sealed class SwitchableTracingOptions : IOptions<TracingOptions>
    {
        public bool Fails { get; set; }

        public TracingOptions Value => Fails ? throw new InvalidDataException("Synthetic failure") : new TracingOptions();
    }

    private static WebApplicationFactory<Program> CreateFactory(int capacity)
    {
        return new TestWebApplicationFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((context, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["HONUA_DEV_AUTH"] = "true",
                        // The bypass needs an explicit operator
                        // acknowledgement in addition to HONUA_DEV_AUTH.
                        ["HONUA_DEV_AUTH_ALLOW_BYPASS"] = "true",
                        ["Monitoring:RecentErrors:Capacity"] = capacity.ToString(CultureInfo.InvariantCulture)
                    });
                });
            });
    }

    private static DefaultHttpContext CreateContext(string path, string traceId)
    {
        var context = new DefaultHttpContext
        {
            TraceIdentifier = traceId
        };
        context.Request.Path = path;
        return context;
    }

    private static StandardErrorResponse CreateError()
        => new(StatusCodes.Status500InternalServerError, "Internal Server Error", "Synthetic error");
}
