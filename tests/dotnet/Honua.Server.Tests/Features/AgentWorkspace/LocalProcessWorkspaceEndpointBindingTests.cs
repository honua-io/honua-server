// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.AgentWorkspace;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.AgentWorkspace;

public sealed class LocalProcessWorkspaceEndpointBindingTests
{
    // Minimal APIs treat a parameter type that declares a method named BindAsync as a custom binder,
    // and refuse to build the endpoint unless that method has the binder shape. The JIT image builds
    // endpoints with this runtime factory (the AOT build uses generated code), so the server then
    // fails at startup.
    [UnitTest]
    public void GatewayParameter_IsBoundFromServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILocalProcessWorkspaceGateway>(_ => throw new InvalidOperationException("Not resolved while building."));
        using var provider = services.BuildServiceProvider();

        var result = RequestDelegateFactory.Create(
            (ILocalProcessWorkspaceGateway gateway) => Results.NoContent(),
            new RequestDelegateFactoryOptions { ServiceProvider = provider });

        Assert.NotNull(result.RequestDelegate);
        Assert.DoesNotContain(result.EndpointMetadata, metadata => metadata is IAcceptsMetadata);
    }
}
