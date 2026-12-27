// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.Scene;
using Honua.Protocols.Scene.I3s;
using Honua.TestKit.Hosting;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Honua.Protocols.Scene.ComponentTests;

[Protocol(ProtocolNames.Scene)]
public sealed class SceneComponentTests
{
    // The server removes Age before a response leaves, so the host marks a replayed entry for the tests that prove cache reuse.
    internal const string OutputCacheHitHeader = "X-Test-Output-Cache-Hit";

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task PublicAsset_ConditionalAndRangeRequests_PreserveWireContract()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.GetAsync("/scenes/public/tileset.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        response.Headers.ETag.Should().NotBeNull();
        response.Headers.CacheControl!.Public.Should().BeTrue();
        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/scenes/public/tileset.json");
        conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        using var unchanged = await host.Client.SendAsync(conditional);
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        using var range = new HttpRequestMessage(HttpMethod.Get, "/scenes/public/tiles/0.b3dm");
        range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 7);
        using var partial = await host.Client.SendAsync(range);
        partial.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await partial.Content.ReadAsByteArrayAsync()).Should().HaveCount(8);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    public async Task ProtectedAsset_DeniesAnonymous_AndUnrelatedRoutesAreAbsent()
    {
        await using var host = await StartAsync();
        using var denied = await host.Client.GetAsync("/scenes/protected/tileset.json");
        denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var route in new[] { "/odata/$metadata", "/stac", "/sta/v1.1/Things" })
        {
            using var missing = await host.Client.GetAsync(route);
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    internal static Task<ComponentTestHost> StartAsync(SceneHostOptions? hostOptions = null)
    {
        var host = hostOptions ?? new SceneHostOptions();
        var root = host.AssetRoot ?? FindFixture();
        return ComponentTestHost.StartAsync(builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Scenes:Datasets:0:Id"] = host.SceneId,
                ["Scenes:Datasets:0:Name"] = "Public fixture",
                ["Scenes:Datasets:0:AssetRoot"] = root,
                ["Scenes:Datasets:1:Id"] = "protected",
                ["Scenes:Datasets:1:Name"] = "Protected fixture",
                ["Scenes:Datasets:1:AssetRoot"] = root,
                ["Scenes:Datasets:1:AccessPolicy:AllowAnonymous"] = "false"
            });
            host.Configure?.Invoke(builder);
            builder.Services.AddScene(builder.Configuration);
            // Scene asset revalidation calls IETagService directly. Production registers it with observability.
            builder.Services.AddETags();
            if (host.ResponseCompression)
            {
                builder.Services.AddResponseCompression(options =>
                    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>());
            }
            if (host.Generations is not null)
            {
                builder.Services.AddSingleton(host.Generations);
            }
            builder.Services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
            builder.Services.Configure<OutputCacheTtlOptions>(_ => { });
            OutputCachingRegistration.ConfigureOutputCaching(builder.Services, builder.Configuration);
            AddProductionLicensingAndAuthentication(builder.Services, builder.Configuration);
        }, app =>
        {
            app.UseGlobalExceptionHandling();
            app.UseMiddleware<AuthenticationResponseCacheMiddleware>();
            if (host.ResponseCompression)
            {
                app.UseResponseCompression();
            }
            MarkOutputCacheHits(app);
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseWhen(context => OutputCachingRegistration.HasLiveOutputCacheEntitlements(context.RequestServices),
                static entitled => entitled.UseOutputCache());
            app.MapSceneEndpoints();
            app.MapI3sSceneServerEndpoints();
            app.MapSceneDiscoveryEndpoints();
        });
    }

    // The supported production disabled licensing mode, without test entitlements.
    private static void AddProductionLicensingAndAuthentication(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<DisabledLicenseService>();
        services.TryAddSingleton<ILicenseEntitlementService>(sp => sp.GetRequiredService<DisabledLicenseService>());
        services.TryAddSingleton<ILicenseStatusProvider>(sp => sp.GetRequiredService<DisabledLicenseService>());
        services.AddApiKeyAuthentication(configuration);
        services.Configure<ApiKeyAuthenticationOptions>(options =>
        {
            options.EnvironmentName = "Production";
            options.AdminPassword = "Component-Scene-Only-8!Yq";
        });
    }

    private static void MarkOutputCacheHits(IApplicationBuilder app)
        => app.Use(static (context, next) =>
        {
            context.Response.OnStarting(static state =>
            {
                var response = ((HttpContext)state).Response;
                if (response.Headers.ContainsKey("Age"))
                {
                    response.Headers[OutputCacheHitHeader] = "1";
                }

                return Task.CompletedTask;
            }, context);
            return next(context);
        });

    private static string FindFixture()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "tests", "fixtures", "scenes", "fixture-tileset");
            if (Directory.Exists(path))
            {
                return path;
            }
        }
        throw new DirectoryNotFoundException("Canonical scene fixture was not found.");
    }
}

// How a scene component test host is set up: its asset root and scene id, and the optional services it adds.
internal sealed record SceneHostOptions
{
    public string? AssetRoot { get; init; }

    public string SceneId { get; init; } = "public";

    public IConfigurationGenerationSource? Generations { get; init; }

    public bool ResponseCompression { get; init; }

    public Action<WebApplicationBuilder>? Configure { get; init; }
}
