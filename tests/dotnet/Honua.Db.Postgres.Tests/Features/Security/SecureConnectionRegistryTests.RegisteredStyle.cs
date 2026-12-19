// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Styling;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Security;

public partial class SecureConnectionRegistryTests
{
    [IntegrationTest]
    public async Task TryGetRegisteredLayerStyleAsync_NameAndGuid_ReturnsCurrentStyleAndConnection()
    {
        var connection = await _registry.GetConnectionByNameAsync("test");
        Assert.NotNull(connection);
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        var lookup = Assert.IsAssignableFrom<IRegisteredLayerStyleLookup>(catalog);
        var expected = await catalog.GetLayerStyleAsync(1);
        Assert.NotNull(expected);
        foreach (var id in new[] { connection.Name, connection.ConnectionId.ToString("D") })
        {
            var registration = new LayerRegistration(_registry, id);
            var result = await lookup.TryGetRegisteredLayerStyleAsync(registration, 1, CancellationToken.None);
            Assert.NotNull(result);
            Assert.Equal(expected, result.Style);
            Assert.Equal(connection.ConnectionId, result.Connection?.ConnectionId);
        }
    }

    [IntegrationTest]
    public async Task TryGetRegisteredLayerStyleAsync_MissingRows_DistinguishesMissFromDeclinedLookup()
    {
        var lookup = Assert.IsAssignableFrom<IRegisteredLayerStyleLookup>(_fixture.GetService<ILayerStyleCatalog>());
        var missing = new LayerRegistration(_registry, $"absent-{Guid.NewGuid():N}");
        var result = await lookup.TryGetRegisteredLayerStyleAsync(missing, 1, CancellationToken.None);
        Assert.NotNull(result);
        Assert.NotNull(result.Style);
        Assert.Null(result.Connection);

        var registered = new LayerRegistration(_registry, "test");
        var noStyle = await lookup.TryGetRegisteredLayerStyleAsync(registered, int.MaxValue, CancellationToken.None);
        Assert.NotNull(noStyle);
        Assert.Null(noStyle.Style);
        Assert.NotNull(noStyle.Connection);
    }

    [IntegrationTest]
    public async Task TryGetRegisteredLayerStyleAsync_UnrelatedProviderOrCallerTransaction_DeclinesWithoutReading()
    {
        var registration = new LayerRegistration(_registry, "test");
        var other = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var unrelated = Assert.IsAssignableFrom<IRegisteredLayerStyleLookup>(new PostgresLayerStyleCatalog(other));
        Assert.Null(await unrelated.TryGetRegisteredLayerStyleAsync(registration, 1, CancellationToken.None));
        Assert.Empty(other.ReceivedCalls());

        var provider = _fixture.GetService<IPrimaryDatabaseConnectionProvider>();
        var lookup = Assert.IsAssignableFrom<IRegisteredLayerStyleLookup>(new PostgresLayerStyleCatalog(provider, "honua"));
        Assert.NotNull(await lookup.TryGetRegisteredLayerStyleAsync(registration, 1, CancellationToken.None));
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Null(await lookup.TryGetRegisteredLayerStyleAsync(registration, 1, CancellationToken.None));
            ambient.Complete();
        }

        await PostgresMutationTransaction.ExecuteAsync(provider, async () =>
        {
            Assert.Null(await lookup.TryGetRegisteredLayerStyleAsync(registration, 1, CancellationToken.None));
            return true;
        }, static _ => false, CancellationToken.None);
    }
}
