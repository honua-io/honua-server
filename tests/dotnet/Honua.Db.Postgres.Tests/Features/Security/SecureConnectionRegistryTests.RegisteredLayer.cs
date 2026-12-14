// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Authorization;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Security;

public partial class SecureConnectionRegistryTests
{
    [IntegrationTest]
    public async Task TryGetRegisteredLayerPoliciesAsync_UnreadableRegistration_DefersToPolicyFirstPath()
    {
        var provider = _fixture.GetService<IPrimaryDatabaseConnectionProvider>();
        var lookup = Assert.IsAssignableFrom<IRegisteredLayerPolicyLookup>(new PostgresFieldMaskPolicyStore(provider, "honua"));
        var registration = await _registry.CreateConnectionAsync(DataConnection.CreateWithEncryptedCredentials(
            name: $"legacy-{Guid.NewGuid():N}", host: "localhost", port: 5432, databaseName: "testdb",
            username: "testuser", encryptedConnectionString: [1, 2, 3], encryptionKeyVersion: 1, createdBy: "test"));
        try
        {
            await using var connection = await provider.OpenConnectionAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE honua.data_connections SET health_status = NULL WHERE connection_id = @id";
            var id = command.CreateParameter();
            id.ParameterName = "id";
            id.Value = registration.ConnectionId;
            command.Parameters.Add(id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());

            var query = new RegisteredLayerQuery(registration.Name, ["alpha"], "parcels");
            Assert.Null(await lookup.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None));
        }
        finally
        {
            await _registry.DeleteConnectionAsync(registration.ConnectionId);
        }
    }

    [IntegrationTest]
    public async Task TryGetRegisteredLayerPoliciesAsync_NameAndGuid_ReturnsRegistrationAndMatchingMasks()
    {
        var registered = await _registry.GetConnectionByNameAsync("test");
        Assert.NotNull(registered);
        var store = _fixture.GetService<IFieldMaskPolicyStore>();
        var lookup = Assert.IsAssignableFrom<IRegisteredLayerPolicyLookup>(store);
        var mask = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Service = "alpha",
            Layer = $"parcels-{Guid.NewGuid():N}",
            Role = "*",
            Attribute = "name"
        });
        try
        {
            foreach (var id in new[] { registered.Name, registered.ConnectionId.ToString("D") })
            {
                var query = new RegisteredLayerQuery(id, ["ALPHA", "beta"], mask.Layer);
                var result = await lookup.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None);
                Assert.NotNull(result);
                Assert.Equal(mask.PolicyId, Assert.Single(result.Policies).PolicyId);
                Assert.NotNull(result.Connection);
                Assert.Equal(registered.ConnectionId, result.Connection.ConnectionId);
                Assert.Equal(registered.Provider, result.Connection.Provider);
            }
        }
        finally
        {
            await store.DeletePolicyAsync(mask.PolicyId);
        }
    }

    [IntegrationTest]
    public async Task TryGetRegisteredLayerPoliciesAsync_DifferentProviderOrNamedOverride_DeclinesBatch()
    {
        var query = new RegisteredLayerQuery("test", ["alpha"], "parcels");
        var other = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var unrelated = Assert.IsAssignableFrom<IRegisteredLayerPolicyLookup>(new PostgresFieldMaskPolicyStore(other));
        Assert.Null(await unrelated.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None));
        Assert.Empty(other.ReceivedCalls());

        using var configuration = new ConfigurationManager { ["Database:SecureConnection:Name"] = "override" };
        using var named = new SecureConnectionAwareDatabaseProvider(
            _fixture.GetService<IPrimaryDatabaseConnectionProvider>(),
            _fixture.GetService<ISecureConnectionResolver>(),
            _fixture.GetService<SecureConnectionDataSourceCache>(),
            configuration,
            NullLogger<SecureConnectionAwareDatabaseProvider>.Instance);
        var overridden = Assert.IsAssignableFrom<IRegisteredLayerPolicyLookup>(new PostgresFieldMaskPolicyStore(named));
        Assert.Null(await overridden.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None));
    }

    [IntegrationTest]
    public async Task TryGetRegisteredLayerPoliciesAsync_CallerTransaction_DeclinesBatch()
    {
        var provider = _fixture.GetService<IPrimaryDatabaseConnectionProvider>();
        var lookup = Assert.IsAssignableFrom<IRegisteredLayerPolicyLookup>(new PostgresFieldMaskPolicyStore(provider, "honua"));
        var query = new RegisteredLayerQuery("test", ["alpha"], "parcels");
        Assert.NotNull(await lookup.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None));
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Null(await lookup.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None));
            ambient.Complete();
        }

        await PostgresMutationTransaction.ExecuteAsync(
            provider,
            async () =>
            {
                Assert.Null(await lookup.TryGetRegisteredLayerPoliciesAsync(_registry, query, CancellationToken.None));
                return true;
            },
            static _ => false,
            CancellationToken.None);
    }
}
