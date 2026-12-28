// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Errors;

[Collection("Unit")]
public sealed class ProtocolOutageErrorContractTests
{
    [UnitTheory]
    [MemberData(nameof(DatabaseOutageTestScenarios.MatrixData), MemberType = typeof(DatabaseOutageTestScenarios))]
    public async Task QueryFailure_AcrossProtocolsAndOutages_ReturnsRetryableUnavailableWithoutLeaks(
        string path,
        string outageName)
    {
        var exception = DatabaseOutageTestScenarios.CreateOutage(outageName);
        var (status, body, retryable) = await ExecuteAsync(
            path,
            ctx => StandardErrorHelpers.CreateQueryFailure(ctx, exception, "query failed"));
        var scenario = $"{path} ({outageName})";

        retryable.Should().Be("true", scenario);
        AssertNoLeaks(body, scenario);

        if (path.StartsWith("/rest/services/", StringComparison.Ordinal))
        {
            // GeoServices REST wraps service-unavailable failures in HTTP 200 with error.code=503.
            status.Should().Be(StatusCodes.Status200OK, scenario);
            using var document = JsonDocument.Parse(body);
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable, scenario);
            error.GetProperty("retryable").GetBoolean().Should().BeTrue(scenario);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace(scenario);
            return;
        }

        status.Should().Be(StatusCodes.Status503ServiceUnavailable, scenario);
    }

    [UnitTheory]
    [MemberData(nameof(DatabaseOutageTestScenarios.OutageNames), MemberType = typeof(DatabaseOutageTestScenarios))]
    public async Task ODataQueryFailure_AcrossOutages_ReturnsServiceUnavailableWithoutLeaks(string outageName)
    {
        var exception = DatabaseOutageTestScenarios.CreateOutage(outageName);
        var (status, body, _) = await ExecuteAsync(
            "/odata/Features",
            ctx => ODataUtilityService.CreateODataFailure(ctx, exception, "An error occurred processing the OData request"));
        var scenario = $"/odata/Features ({outageName})";

        // ODataUtilityService.CreateODataFailure maps transient DB outages to HTTP 503 (without Honua-Retryable header).
        status.Should().Be(StatusCodes.Status503ServiceUnavailable, scenario);
        AssertNoLeaks(body, scenario);
    }

    private static void AssertNoLeaks(string body, string scenario)
    {
        body.Should().NotBeNullOrWhiteSpace(scenario);
        body.Should().NotContainAny(DatabaseOutageTestScenarios.SecretMarkers, scenario);
    }

    private static async Task<(int Status, string Body, string? Retryable)> ExecuteAsync(
        string path,
        Func<HttpContext, IResult> action)
    {
        await using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        using var stream = new MemoryStream();
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        context.Request.Path = path;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("api.example.com");
        context.Response.Body = stream;
        context.Features.Set<IHttpResponseFeature>(new HttpResponseFeature());

        await action(context).ExecuteAsync(context);

        var body = Encoding.UTF8.GetString(stream.ToArray());
        var retryable = context.Response.Headers.TryGetValue("Honua-Retryable", out var value)
            ? value.ToString()
            : null;
        return (context.Response.StatusCode, body, retryable);
    }
}
