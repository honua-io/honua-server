// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Export;
using Honua.Server.Features.Infrastructure.AuditLog.Export;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.AuditLog;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class AuditDeadLetterStoreRegistrationTests
{
    [UnitTest]
    public void Registration_WithoutDatabase_PreservesLocalFallback()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddHonuaAuditExport(configuration);
        services.AddHonuaAuditExport(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAuditDeadLetterStore>().Should().BeOfType<InMemoryAuditDeadLetterStore>();
        services.Count(item => item.ServiceType == typeof(IAuditDeadLetterStore)).Should().Be(1);
    }

    [UnitTest]
    public void Registration_WithDatabase_SelectsSharedStore()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=registration_only");
        services.AddSingleton(dataSource);
        services.AddSingleton(new JobStoreDatabase(dataSource));
        services.AddHonuaAuditExport(configuration);
        services.AddHonuaAuditExport(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAuditDeadLetterStore>().Should().BeOfType<PostgresAuditDeadLetterStore>();
        services.Count(item => item.ServiceType == typeof(IAuditDeadLetterStore)).Should().Be(1);
    }

    [UnitTest]
    public void Registration_WithCustomStore_PreservesOverride()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var custom = Substitute.For<IAuditDeadLetterStore>();
        services.AddSingleton(custom);
        services.AddHonuaAuditExport(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAuditDeadLetterStore>().Should().BeSameAs(custom);
    }
}
