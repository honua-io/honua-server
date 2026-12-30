// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.ControlPlane;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Server.Features.Infrastructure.McpSessions;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Startup;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class McpProvenanceReceiptStoreRegistrationTests
{
    [UnitTest]
    public void Registration_WithoutDatabase_PreservesInMemoryFallback()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddLogging();
        services.AddPostgresSharedState(configuration);
        services.AddMcpDataAccessSurface(configuration);
        services.AddPostgresSharedState(configuration);
        services.AddMcpDataAccessSurface(configuration);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IMcpProvenanceReceiptStore>().Should().BeOfType<InMemoryMcpProvenanceReceiptStore>();
        services.Count(item => item.ServiceType == typeof(IMcpProvenanceReceiptStore)).Should().Be(1);
    }

    [UnitTest]
    public void Registration_WithDatabase_SelectsPostgresStoreAndRegistersSweep()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=registration_only");
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton(dataSource);
        services.AddSingleton(new JobStoreDatabase(dataSource));
        services.AddMcpDataAccessSurface(configuration);
        services.AddPostgresSharedState(configuration);
        services.AddMcpDataAccessSurface(configuration);
        services.AddPostgresSharedState(configuration);

        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IMcpProvenanceReceiptStore>();
        store.Should().BeOfType<PostgresMcpProvenanceReceiptStore>();
        provider.GetServices<IExpiredRowSweep>().OfType<PostgresMcpProvenanceReceiptStore>().Should().ContainSingle()
            .Which.Should().BeSameAs(store);
        services.Count(item => item.ServiceType == typeof(IMcpProvenanceReceiptStore)).Should().Be(1);
    }

    [UnitTest]
    public void Registration_WithCustomStore_PreservesOverride()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var custom = Substitute.For<IMcpProvenanceReceiptStore>();
        services.AddLogging();
        services.AddSingleton(custom);
        services.AddPostgresSharedState(configuration);
        services.AddMcpDataAccessSurface(configuration);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IMcpProvenanceReceiptStore>().Should().BeSameAs(custom);
    }
}
