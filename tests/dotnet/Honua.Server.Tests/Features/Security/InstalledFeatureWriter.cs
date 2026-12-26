// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Server.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Security;

// The test host registers a bare feature writer. This puts back the one that an installed server registers, with
// everything the server wraps around it.
internal static class InstalledFeatureWriter
{
    public static void Use(IServiceCollection services)
    {
        var installed = new ServiceCollection();
        InfrastructureCompositionRoot.RegisterInfrastructureServices(
            installed,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataSource:Provider"] = "postgis",
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test",
            }).Build());
        services.RemoveAll<IFeatureWriter>();
        services.Add(installed.Single(static service => service.ServiceType == typeof(IFeatureWriter)));
    }
}
