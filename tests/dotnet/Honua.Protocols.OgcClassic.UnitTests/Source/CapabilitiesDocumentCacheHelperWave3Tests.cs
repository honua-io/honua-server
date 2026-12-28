// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Classic;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Protocols.OgcClassic.UnitTests;

[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Cache)]
public sealed class CapabilitiesDocumentCacheHelperWave3Tests
{
    [UnitTest]
    public async Task GetOrBuildAsync_AuthenticatedWithRowLevelSecurityFilterSource_BypassesCache()
    {
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        await using var services = new ServiceCollection()
            .AddSingleton(new MetadataDocumentByteCache())
            .AddSingleton(rls)
            .BuildServiceProvider();

        var builds = 0;
        Task<PooledUtf8ContentResult> BuildAsync()
        {
            builds++;
            return Task.FromResult(PooledTextBuilder.ToUtf8Result(new StringBuilder($"<Capabilities v=\"{builds}\"/>"), "application/xml"));
        }

        var callerA = NewAuthenticatedContext(services, "user-1", "region-a");
        var callerB = NewAuthenticatedContext(services, "user-1", "region-b");

        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(callerA, "wms-key", BuildAsync);
        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(callerB, "wms-key", BuildAsync);

        Assert.Equal(2, builds);
    }

    [UnitTest]
    public async Task GetOrBuildAsync_AnonymousWithRowLevelSecurityFilterSource_StillCaches()
    {
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        await using var services = new ServiceCollection()
            .AddSingleton(new MetadataDocumentByteCache())
            .AddSingleton(rls)
            .BuildServiceProvider();

        var builds = 0;
        Task<PooledUtf8ContentResult> BuildAsync()
        {
            builds++;
            return Task.FromResult(PooledTextBuilder.ToUtf8Result(new StringBuilder("<Capabilities/>"), "application/xml"));
        }

        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(new DefaultHttpContext { RequestServices = services }, "wms-key", BuildAsync);
        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(new DefaultHttpContext { RequestServices = services }, "wms-key", BuildAsync);

        Assert.Equal(1, builds);
    }

    [UnitTest]
    public async Task GetOrBuildAsync_AuthenticatedWithFieldMaskSource_BypassesCache()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        await using var services = new ServiceCollection()
            .AddSingleton(new MetadataDocumentByteCache())
            .AddSingleton(masks)
            .BuildServiceProvider();

        var builds = 0;
        Task<PooledUtf8ContentResult> BuildAsync()
        {
            builds++;
            return Task.FromResult(PooledTextBuilder.ToUtf8Result(new StringBuilder($"<Capabilities v=\"{builds}\"/>"), "application/xml"));
        }

        var callerA = NewAuthenticatedContext(services, "user-1", "region-a");
        var callerB = NewAuthenticatedContext(services, "user-1", "region-b");

        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(callerA, "wms-key", BuildAsync);
        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(callerB, "wms-key", BuildAsync);

        Assert.Equal(2, builds);
    }

    [UnitTest]
    public async Task GetOrBuildAsync_AnonymousWithFieldMaskSource_StillCaches()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        await using var services = new ServiceCollection()
            .AddSingleton(new MetadataDocumentByteCache())
            .AddSingleton(masks)
            .BuildServiceProvider();

        var builds = 0;
        Task<PooledUtf8ContentResult> BuildAsync()
        {
            builds++;
            return Task.FromResult(PooledTextBuilder.ToUtf8Result(new StringBuilder("<Capabilities/>"), "application/xml"));
        }

        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(new DefaultHttpContext { RequestServices = services }, "wms-key", BuildAsync);
        await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(new DefaultHttpContext { RequestServices = services }, "wms-key", BuildAsync);

        Assert.Equal(1, builds);
    }

    private static DefaultHttpContext NewAuthenticatedContext(IServiceProvider services, string subject, string region) =>
        new()
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", subject),
                new Claim(ClaimTypes.Role, "reader"),
                new Claim("region", region),
            ], "Bearer")),
        };
}
