// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class ServingObservabilityContractTests
{
    [UnitTheory]
    [InlineData("/rest/services/demo/FeatureServer/0/query", "FeatureServer", 500)]
    [InlineData("/rest/services/demo/FeatureServer/0/query", "FeatureServer", 503)]
    [InlineData("/rest/services/demo/FeatureServer/0/query", "FeatureServer", 400)]
    [InlineData("/rest/services/demo/FeatureServer/0/query", "FeatureServer", 412)]
    public async Task ServedError_CountsInTheServingViewUnderItsProtocol(string path, string protocol, int code)
    {
        await using var app = await StartServingHostAsync(path, code);
        using var client = app.GetTestClient();
        using var metrics = new Metrics();
        var before = CountErrors(protocol);

        using var response = await client.GetAsync(path);
        await app.StopAsync();

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        var serving = Assert.Single(metrics.Samples, sample => sample.Name == "honua_serving_request_duration_ms");
        Assert.Equal(protocol, serving.Tags[HonuaTelemetry.Tags.Protocol]);
        Assert.Equal($"{code / 100}xx", serving.Tags["status_class"]);
        Assert.Equal(before + (code >= 500 ? 1 : 0), CountErrors(protocol));
    }

    private static long CountErrors(string protocol)
        => HonuaTelemetry.GetServingLatencySnapshot().Protocols.SingleOrDefault(item => item.Protocol == protocol)?.ErrorCount ?? 0;

    private static async Task<WebApplication> StartServingHostAsync(string path, int code)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.Configure<OpsFindingsOptions>(options => options.ServingLatencyWarmUpMinutes = 0);
        var app = builder.Build();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.MapGet(path, (HttpContext context) =>
            StandardErrorResponseFormatter.WriteErrorAsync(context, new StandardErrorResponse(code, "Test error", "Synthetic failure")));
        await app.StartAsync();
        return app;
    }
}
