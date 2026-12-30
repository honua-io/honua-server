// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class LayerValidationRegistrationTests
{
    [UnitTest]
    public void AddEnhancedAdminServices_WithLogging_GivesLayerValidationALogger()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ITableDiscoveryService>());
        services.AddSingleton(Substitute.For<IAdoNetDatabaseConnectionProvider>());
        services.AddEnhancedAdminServices();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var dependencies = scope.ServiceProvider.GetRequiredService<LayerValidationDependencies>();

        Assert.NotNull(dependencies.Logger);
    }
}
