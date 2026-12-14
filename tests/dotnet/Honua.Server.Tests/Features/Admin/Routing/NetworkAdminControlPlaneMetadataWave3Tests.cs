// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Routing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.Routing;

[Protocol(TestProtocols.Admin)]
public sealed class NetworkAdminControlPlaneMetadataWave3Tests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Route5_AllNetworkDatasetAndTopologyAdminEndpoints_AttachTenantIndependentControlPlaneMetadata()
    {
        using var host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddLogging();
                        services.AddApiVersioning();
                        services.AddAuthorization(options =>
                        {
                            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireAuthenticatedUser());
                        });
                        services.AddSingleton(Substitute.For<INetworkDatasetStore>());
                        services.AddSingleton(Substitute.For<INetworkTopologyEditStore>());
                        services.AddSingleton(Substitute.For<INetworkTopologyGenerationStore>());
                        services.AddSingleton(Substitute.For<INetworkTopologyPromotionStore>());
                        services.AddSingleton(Substitute.For<INetworkTopologyRebuildStore>());
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseAuthorization();
                        app.UseEndpoints(endpoints =>
                        {
                            endpoints.MapNetworkDatasetAdminEndpoints();
                            endpoints.MapNetworkTopologyEditAdminEndpoints();
                            endpoints.MapNetworkTopologyPromotionAdminEndpoints();
                            endpoints.MapNetworkTopologyRebuildAdminEndpoints();
                        });
                    });
            })
            .Build();

        await host.StartAsync();

        var endpoints = host.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText is { } raw
                && raw.Contains("/admin/network-datasets", StringComparison.Ordinal))
            .ToArray();

        endpoints.Should().HaveCountGreaterThanOrEqualTo(13,
            "all four network-dataset and topology admin endpoint groups must be mapped");

        foreach (var endpoint in endpoints)
        {
            endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>()
                .Should().NotBeNull(
                    $"platform-admin endpoint '{endpoint.RoutePattern.RawText}' must allow tenantless OIDC platform-admin tokens");
        }
    }
}
