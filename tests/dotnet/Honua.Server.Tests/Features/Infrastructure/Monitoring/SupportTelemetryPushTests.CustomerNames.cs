// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.Plugins;
using Honua.Plugins.Abstractions;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.Server.Features.Plugins;
using Honua.Server.Startup;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenTelemetry.Metrics;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

// Text an operator or a plugin author chooses must not leave the server.
public sealed partial class SupportTelemetryPushTests
{
    private const string ImageReference = "registry.example.org/team/honua:prod";

    private static readonly string Hex = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    public static TheoryData<string, string?> ConfiguredDigests => new()
    {
        { "sha256:" + Hex, "sha256:" + Hex },
        { ImageReference, null },
        { ImageReference + "@sha256:" + Hex, null },
        { "sha256:" + Hex + "-" + LayerName, null },
        { "sha256:" + Hex[1..], null },
        { "sha256:" + Hex[1..] + "g", null },
        { Hex, null },
    };

    [UnitTheory]
    [MemberData(nameof(ConfiguredDigests))]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ConfiguredDigest_IsSentOnlyAsASha256Digest(string configured, string? expected)
    {
        var body = await PushAsync(services => services.PostConfigure<SupportTelemetryPushOptions>(options =>
        {
            options.ArtifactDigest = configured;
            options.PlatformLockDigest = configured;
        }));

        AssertHoldsNoPlantedValue(body);
        body.Should().NotContain("registry.example.org");
        using var document = JsonDocument.Parse(body);
        var health = document.RootElement.GetProperty("health");
        ReadOptionalText(health, "artifactDigest").Should().Be(expected);
        ReadOptionalText(health, "platformLockDigest").Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ErrorOnPluginRoutes_SendsAFixedTemplate()
    {
        await using var app = CreateApp(services => services.AddHonuaPlugins(
            new ConfigurationBuilder().Build(),
            plugins =>
            {
                plugins.Add<PrivatelyNamedPlugin>();
                plugins.Add<PrivatelyNamedHeadOnlyPlugin>();
            }));
        app.MapHonuaPluginEndpoints();

        await AssertEveryRouteIsSentAsAsync(app, "/plugins/{custom}", expectedRoutes: 3);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ErrorOnConfiguredMetricsPath_SendsAFixedTemplate()
    {
        await using var app = CreateApp(
            services => services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddPrometheusExporter()),
            (PrometheusOptions.SectionName + ":Path", $"/{LayerName}/metrics"));
        ServerSurfacePlaneEndpoints.MapMetricsScrapeEndpoint(app);

        await AssertEveryRouteIsSentAsAsync(app, "configured-metrics-path", expectedRoutes: 1);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ErrorOnConfiguredEventPath_SendsAFixedTemplate()
    {
        await using var app = CreateApp(
            static _ => { },
            (ControlPlaneLambdaConnectionRelease.HandlerSelectorKey, ControlPlaneLambdaEventEndpoint.BatchEventHandler),
            (ControlPlaneLambdaEventEndpoint.PassThroughPathKey, $"/{LayerName}/events"));
        app.MapControlPlaneLambdaEventEndpoint(app.Configuration);

        await AssertEveryRouteIsSentAsAsync(app, "configured-event-path", expectedRoutes: 1);
    }

    public static TheoryData<Exception, string> ThrownExceptions => new()
    {
        { new CountyParcelImportException(), "InternalServerError" },
        { new InvalidDataException(), nameof(InvalidDataException) },
        { new JsonException(), nameof(JsonException) },
        { new NpgsqlException(), nameof(NpgsqlException) },
        { new DagSourceIncompleteReadException(string.Empty), nameof(DagSourceIncompleteReadException) },
    };

    [UnitTheory]
    [MemberData(nameof(ThrownExceptions))]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ExceptionType_IsNamedOnlyWhenTheServerShipsIt(Exception thrown, string expected)
    {
        var context = CreateRequest("/healthz/ready", "/healthz/ready", RequestCorrelationId);

        var body = await PushRecordedErrorAsync(buffer => buffer.Record(
            context,
            StandardErrorResponse.FromException(thrown) with { StatusCode = StatusCodes.Status500InternalServerError }));

        ReadOnlyError(body).GetProperty("errorType").GetString().Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ShippedAssemblies_ContainEveryHonuaAssemblyTheServerReferences()
    {
        var referenced = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Queue<Assembly>([typeof(SupportTelemetryPushClient).Assembly]);
        while (pending.TryDequeue(out var assembly))
        {
            if (referenced.TryAdd(assembly.GetName().Name!, assembly))
            {
                assembly.GetReferencedAssemblies()
                    .Where(name => name.Name!.StartsWith("Honua.", StringComparison.Ordinal))
                    .ToList()
                    .ForEach(name => pending.Enqueue(Assembly.Load(name)));
            }
        }

        referenced.Values.Where(assembly => !ShippedAssemblies.Contains(assembly.GetTypes()[0])).Should().BeEmpty();
    }

    private static WebApplication CreateApp(
        Action<IServiceCollection> configure,
        params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(settings.ToDictionary(item => item.Key, item => (string?)item.Value));
        configure(builder.Services);
        return builder.Build();
    }

    private static async Task AssertEveryRouteIsSentAsAsync(IEndpointRouteBuilder app, string expected, int expectedRoutes)
    {
        var endpoints = app.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToArray();
        endpoints.Should().HaveCount(expectedRoutes);
        endpoints.Should().OnlyContain(endpoint => endpoint.RoutePattern.RawText!.Contains(LayerName));
        foreach (var endpoint in endpoints)
        {
            var context = CreateRequest($"/{LayerName}", routeTemplate: null, RequestCorrelationId);
            context.SetEndpoint(endpoint);

            var body = await PushRecordedErrorAsync(buffer =>
                buffer.Record(context, StandardErrorResponse.InternalServerError("Failure")));

            AssertHoldsNoPlantedValue(body);
            ReadOnlyError(body).GetProperty("routeTemplate").GetString().Should().Be(expected);
        }
    }

    private static string? ReadOptionalText(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) ? value.GetString() : null;

    // This assembly is not part of the server, so it stands for a plugin's.
    private sealed class CountyParcelImportException : Exception;

    [Plugin("private-get", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class PrivatelyNamedPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["GET"];

        public string Pattern => LayerName + "/{parcel}";

        public bool RequiresAuthorization => true;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => throw new CountyParcelImportException();
    }

    [Plugin("private-head", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class PrivatelyNamedHeadOnlyPlugin : ICustomEndpoint
    {
        public IReadOnlyList<string> Methods { get; } = ["HEAD"];

        public string Pattern => LayerName + "/head";

        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken)
            => throw new CountyParcelImportException();
    }
}
