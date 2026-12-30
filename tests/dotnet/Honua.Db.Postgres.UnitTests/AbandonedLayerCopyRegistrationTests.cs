// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Db.Postgres.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class AbandonedLayerCopyRegistrationTests
{
    [Theory]
    [InlineData(null, 1)]
    [InlineData("handler", 0)]
    public void AddPostgreSqlServices_RunsTheReclaimerExceptInAnEventHandler(string? handler, int expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua_test;Username=honua;Password=test",
            [ControlPlaneEventHandlerHost.HandlerEnvironmentVariable] = handler,
        }).Build();
        var services = new ServiceCollection();

        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);

        services.Count(service => service.ServiceType == typeof(IHostedService)
            && service.ImplementationType == typeof(AbandonedLayerCopyMaintenanceService)).Should().Be(expected);
    }
}
