// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.MultiTenancy;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class TenantCatalogRegistrationTests
{
    [UnitTest]
    public void Registration_WithoutDatabase_PreservesLocalFallback()
    {
        var services = new ServiceCollection();
        services.AddHonuaTenantLifecycle();
        services.AddHonuaTenantLifecycle();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ITenantCatalog>().Should().BeOfType<InMemoryTenantCatalog>();
        services.Count(item => item.ServiceType == typeof(ITenantCatalog)).Should().Be(1);
    }

    [UnitTest]
    public void Registration_WithDatabase_SelectsSharedStore()
    {
        var services = new ServiceCollection();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=registration_only");
        services.AddSingleton(dataSource);
        services.AddSingleton(new JobStoreDatabase(dataSource));
        services.AddHonuaTenantLifecycle();
        services.AddHonuaTenantLifecycle();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ITenantCatalog>().Should().BeOfType<PostgresTenantCatalog>();
        services.Count(item => item.ServiceType == typeof(ITenantCatalog)).Should().Be(1);
    }

    [UnitTest]
    public void Registration_WithCustomStore_PreservesOverride()
    {
        var services = new ServiceCollection();
        var custom = Substitute.For<ITenantCatalog>();
        services.AddSingleton(custom);
        services.AddHonuaTenantLifecycle();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ITenantCatalog>().Should().BeSameAs(custom);
    }
}
