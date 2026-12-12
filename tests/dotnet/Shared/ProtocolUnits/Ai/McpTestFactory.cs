// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

internal static class McpTestFactory
{
    public static DefaultHttpContext AuthenticatedHttpContext(
        string user = "test-user",
        HonuaEdition edition = HonuaEdition.Pro) => new()
        {
            RequestServices = CreateRequestServices(edition),
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, user)], "Test"))
        };

    public static DefaultHttpContext AnonymousHttpContext(
        HonuaEdition edition = HonuaEdition.Pro) => new()
        {
            RequestServices = CreateRequestServices(edition)
        };

    public static DefaultHttpContext AuthenticatedHttpContextWithServices(
        Action<IServiceCollection> configureServices,
        string user = "test-user",
        HonuaEdition edition = HonuaEdition.Pro) => new()
        {
            RequestServices = CreateRequestServices(edition, configureServices),
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, user)], "Test"))
        };

    public static McpPlanInput CreateValidPlanInput() => new()
    {
        PlanId = "plan-1",
        IntentId = "intent-1",
        Steps = new List<McpPlanStepInput>
        {
            new()
            {
                StepId = "step-1",
                Kind = nameof(AnalysisPlanStepKind.Geoprocess),
                ProcessId = "buffer"
            }
        },
        Outputs = new List<string> { nameof(ArtifactKind.FeatureLayer) }
    };

    public static JsonElement ToArguments<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static JsonElement ParseJson(string? json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static ServiceProvider CreateRequestServices(HonuaEdition edition, Action<IServiceCollection>? configureServices = null)
    {
        var license = new TestLicenseEntitlementService(edition);
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ILicenseEntitlementService>(license)
            .AddSingleton<ILicenseStatusProvider>(license);
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
