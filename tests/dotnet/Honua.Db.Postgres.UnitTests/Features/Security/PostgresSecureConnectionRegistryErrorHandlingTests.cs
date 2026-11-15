// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;

namespace Honua.Db.Postgres.Tests.Features.Security;

[Collection("Security")]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresSecureConnectionRegistryErrorHandlingTests
{
    [SecurityTest]
    [Fact]
    public async Task GetActiveConnectionsAsync_InterfaceWrapper_PropagatesUnderlyingException()
    {
        // Regression: previous implementation used ContinueWith + .Result inside the
        // interface adapter, which wraps faults in AggregateException and risks
        // sync-over-async deadlocks under thread-pool starvation. We expect the
        // underlying exception type to bubble up unchanged.
        var expected = new InvalidOperationException("primary database unavailable");
        var provider = new ThrowingPrimaryDatabaseConnectionProvider(expected);
        using var dataSources = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        ISecureConnectionRegistry registry = new PostgresSecureConnectionRegistry(
            provider,
            NullLogger<PostgresSecureConnectionRegistry>.Instance, dataSources);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.GetActiveConnectionsAsync(CancellationToken.None));

        actual.Should().BeSameAs(expected);
    }

    [SecurityTest]
    [Fact]
    public async Task GetActiveConnectionsAsync_InterfaceWrapper_RespectsCancellation()
    {
        // The ContinueWith pre-fix flavour swallowed cancellation when the source
        // task had already completed. The async/await variant should observe a
        // pre-cancelled token before it ever opens a connection.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var provider = new ThrowingPrimaryDatabaseConnectionProvider(
            new OperationCanceledException(cts.Token));
        using var dataSources = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        ISecureConnectionRegistry registry = new PostgresSecureConnectionRegistry(
            provider,
            NullLogger<PostgresSecureConnectionRegistry>.Instance, dataSources);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.GetActiveConnectionsAsync(cts.Token));
    }

    [SecurityTest]
    [Fact]
    public async Task CreateConnectionAsync_NonPostgresDuplicateMessage_DoesNotMapToDuplicateNameError()
    {
        var expectedException = new InvalidOperationException(
            "transient upstream failure while validating duplicate key metadata");
        var provider = new ThrowingPrimaryDatabaseConnectionProvider(expectedException);
        using var dataSources = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var registry = new PostgresSecureConnectionRegistry(
            provider,
            NullLogger<PostgresSecureConnectionRegistry>.Instance, dataSources);

        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: "test-connection",
            host: "localhost",
            port: 5432,
            databaseName: "db",
            username: "user",
            encryptedConnectionString: [1, 2, 3],
            encryptionKeyVersion: 1,
            createdBy: "test");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.CreateConnectionAsync(connection));

        exception.Message.Should().Be(expectedException.Message);
        exception.Should().BeSameAs(expectedException);
    }

    [SecurityTest]
    [Fact]
    public async Task DeleteConnectionAsync_DatabaseFailure_DoesNotRetireCachedSource()
    {
        var expected = new InvalidOperationException("primary database unavailable");
        var provider = new ThrowingPrimaryDatabaseConnectionProvider(expected);
        using var dataSources = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var id = Guid.NewGuid();
        var key = "bound-id:" + id.ToString("D");
        const string connectionString = "Host=localhost;Database=unused;Username=test;Password=test";
        using var existing = dataSources.Acquire(key, connectionString, preservePrimarySchema: false);
        existing.Dispose();
        var registry = new PostgresSecureConnectionRegistry(
            provider, NullLogger<PostgresSecureConnectionRegistry>.Instance, dataSources);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DeleteConnectionAsync(id));

        Assert.Same(expected, error);
        using var retained = dataSources.Acquire(key, connectionString, preservePrimarySchema: false);
        Assert.Same(existing.DataSource, retained.DataSource);
    }

    [SecurityTest]
    [Fact]
    public async Task ManagedConnection_LookupsExposeMetadataWithoutCopyingCredentials()
    {
        var provider = new ThrowingPrimaryDatabaseConnectionProvider(new InvalidOperationException("must not query registry"));
        using var dataSources = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var registry = new PostgresSecureConnectionRegistry(
            provider, NullLogger<PostgresSecureConnectionRegistry>.Instance, dataSources);

        var byId = await registry.GetConnectionAsync(ManagedDataConnection.ConnectionId);
        var byName = await registry.GetConnectionByNameAsync(ManagedDataConnection.Name);

        byId.Should().BeOfType<ManagedDatabaseConnection>();
        byName!.ConnectionId.Should().Be(ManagedDataConnection.ConnectionId);
        byId!.Host.Should().Be("localhost");
        byId.DatabaseName.Should().Be("test");
        byId.ConnectionString.Should().BeEmpty();
        byId.ConnectionStringEncrypted.Should().BeNull();
        byId.SecretRef.Should().BeNull();
        ((ManagedDatabaseConnection)byId).ResolveConnectionString().Should().Be(provider.GetConnectionString());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.GetConnectionAsync(ManagedDataConnection.ConnectionId, new CancellationToken(true)));
    }

    [SecurityTest]
    [Fact]
    public async Task ManagedConnection_RejectsRegistrationMutationAndDeletion()
    {
        var provider = new ThrowingPrimaryDatabaseConnectionProvider(new InvalidOperationException("must not query registry"));
        using var dataSources = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        var registry = new PostgresSecureConnectionRegistry(
            provider, NullLogger<PostgresSecureConnectionRegistry>.Instance, dataSources);
        var reservedName = new DataConnection { Name = ManagedDataConnection.Name.ToUpperInvariant() };
        var reservedId = new DataConnection { ConnectionId = ManagedDataConnection.ConnectionId, Name = "other" };

        foreach (var connection in new[] { reservedName, reservedId })
        {
            var create = await Assert.ThrowsAsync<InvalidOperationException>(() => registry.CreateConnectionAsync(connection));
            create.Message.Should().Contain("configured by the deployment");
            var update = await Assert.ThrowsAsync<InvalidOperationException>(() => registry.UpdateConnectionAsync(connection));
            update.Message.Should().Contain("configured by the deployment");
        }
        var delete = await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DeleteConnectionAsync(ManagedDataConnection.ConnectionId));
        delete.Message.Should().Contain("cannot be deleted");
    }

    private sealed class ThrowingPrimaryDatabaseConnectionProvider(Exception exceptionToThrow) : IPrimaryDatabaseConnectionProvider
    {
        private readonly Exception _exceptionToThrow = exceptionToThrow;

        public string GetConnectionString()
            => "Host=localhost;Database=test;";

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromException<DbConnection>(_exceptionToThrow);

        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromException<(DbConnection Connection, DbTransaction Transaction)>(_exceptionToThrow);

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => Task.FromException<T>(_exceptionToThrow);

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => Task.FromException(_exceptionToThrow);
    }
}
