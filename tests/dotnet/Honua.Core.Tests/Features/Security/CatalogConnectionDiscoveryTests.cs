// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Core.Tests.Features.Security;

public sealed class CatalogConnectionDiscoveryTests
{
    [UnitTest]
    public async Task FindUniqueAsync_ManagedDatabaseWinsOverDuplicateCustomerRegistration()
    {
        var managed = new DataConnection { ConnectionId = ManagedDataConnection.ConnectionId, Name = ManagedDataConnection.Name };
        var customer = new DataConnection { Name = "customer-copy" };
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>()).Returns(new[] { customer, managed });
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(managed.ConnectionId, Arg.Any<CancellationToken>()).Returns("primary");
        var matcher = Substitute.For<ICatalogConnectionIdentityMatcher>();
        using var services = new ServiceCollection().AddSingleton(registry).AddSingleton(resolver).AddSingleton(matcher).BuildServiceProvider();

        var result = await CatalogConnectionDiscovery.FindUniqueAsync(services, "primary", CancellationToken.None);

        result.Connection.Should().BeSameAs(managed);
        result.Ambiguous.Should().BeFalse();
        await resolver.DidNotReceive().ResolveConnectionStringAsync(customer.Name, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task FindUniqueAsync_DuplicateCustomerRegistrationsRemainAmbiguous()
    {
        var first = new DataConnection { Name = "first" };
        var second = new DataConnection { Name = "second" };
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>()).Returns(new[] { first, second });
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("registered");
        var matcher = Substitute.For<ICatalogConnectionIdentityMatcher>();
        matcher.IsMatch(Arg.Any<string>(), "primary", "registered").Returns(true);
        using var services = new ServiceCollection().AddSingleton(registry).AddSingleton(resolver).AddSingleton(matcher).BuildServiceProvider();

        var result = await CatalogConnectionDiscovery.FindUniqueAsync(services, "primary", CancellationToken.None);

        result.Connection.Should().BeNull();
        result.Ambiguous.Should().BeTrue();
    }
}
