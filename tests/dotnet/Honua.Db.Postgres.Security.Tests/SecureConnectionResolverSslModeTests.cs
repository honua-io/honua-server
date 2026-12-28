// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Exceptions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Db.Postgres.Security.Tests;

public sealed partial class SecureConnectionResolverSslModeTests
{
    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("Disable")]
    [InlineData("Allow")]
    [InlineData("Prefer")]
    public async Task ResolveConnectionStringAsync_SslRequiredWithFallbackMode_ThrowsInvalidOperation(string sslMode)
    {
        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: "production-analytics",
            host: "db.example.com",
            port: 5432,
            databaseName: "analytics",
            username: "app",
            encryptedConnectionString: [1, 2, 3],
            encryptionKeyVersion: 1,
            createdBy: "test",
            sslRequired: true,
            sslMode: SslMode.Require);

        var resolver = new SecureConnectionResolver(
            new StubRegistry(connection),
            new StubEncryptionService($"Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode={sslMode}"),
            new ThrowingSecretResolver(),
            NullLogger<SecureConnectionResolver>.Instance);

        var exception = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.Equal("Failed to resolve connection string for 'production-analytics'.", exception.Message);
        Assert.NotNull(exception.InnerException);
        Assert.Contains("allows plaintext fallback", exception.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ConnectionFailureReason.SecurityPolicy, exception.Reason);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("Host=replica.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require", "resolved host does not match configured host")]
    [InlineData("Host=db.example.com;Port=6432;Database=analytics;Username=app;Password=secret;SslMode=Require", "resolved port does not match configured port")]
    public async Task ResolveConnectionStringAsync_SecretReferenceHostOrPortMismatch_ThrowsInvalidOperation(
        string resolvedConnectionString,
        string expectedMessage)
    {
        var connection = DataConnection.CreateWithSecretReference(
            name: "production-analytics",
            host: "db.example.com",
            port: 5432,
            databaseName: "analytics",
            username: "app",
            secretRef: "env:PROD_DB_CONNECTION",
            secretType: "EnvironmentVariable",
            createdBy: "test",
            sslRequired: true,
            sslMode: SslMode.Require);

        var resolver = new SecureConnectionResolver(
            new StubRegistry(connection),
            new StubEncryptionService("Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require"),
            new StubSecretResolver(resolvedConnectionString),
            NullLogger<SecureConnectionResolver>.Instance);

        var exception = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.Equal("Failed to resolve connection string for 'production-analytics'.", exception.Message);
        Assert.NotNull(exception.InnerException);
        Assert.Contains(expectedMessage, exception.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Fact]
    public async Task ResolveConnectionStringAsync_SecretReferenceWithoutDeclaredHostOrPort_ResolvesWithoutTamperCheck()
    {
        // A secret-reference connection created without a declared host/port (see
        // SecureConnectionEndpoints.CreateConnection, which leaves them blank rather than
        // asserting a value the caller never supplied) makes no host/port assertion to
        // tamper-check against. The resolved secret's host/port stand unchallenged —
        // unlike the mismatch cases above, where the connection
        // explicitly declares "db.example.com:5432" and a disagreeing secret is tamper.
        var connection = DataConnection.CreateWithSecretReference(
            name: "production-analytics",
            host: string.Empty,
            port: 0,
            databaseName: "analytics",
            username: "app",
            secretRef: "env:PROD_DB_CONNECTION",
            secretType: "EnvironmentVariable",
            createdBy: "test",
            sslRequired: true,
            sslMode: SslMode.Require);

        const string resolvedConnectionString =
            "Host=replica.example.com;Port=6432;Database=analytics;Username=app;Password=secret;SslMode=Require";

        var resolver = new SecureConnectionResolver(
            new StubRegistry(connection),
            new StubEncryptionService("Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require"),
            new StubSecretResolver(resolvedConnectionString),
            NullLogger<SecureConnectionResolver>.Instance);

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(resolvedConnectionString, resolved);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Fact]
    public async Task ResolveConnectionStringAsync_SecretReferenceWithApiPersistedHostPlaceholder_ResolvesWithoutTamperCheck()
    {
        // SecureConnectionEndpoints.CreateConnection persists Host as the neutral
        // DataConnection.SecretReferenceMetadataPlaceholder — not an empty string — when the
        // caller omits it for a secret-reference connection. The resolver must recognize that
        // exact placeholder as "no host declared" the same way it recognizes string.Empty;
        // comparing it against the resolved secret's real host would reject the documented/common
        // case of every secret-reference connection created through the admin API without a
        // declared host.
        var connection = DataConnection.CreateWithSecretReference(
            name: "production-analytics",
            host: DataConnection.SecretReferenceMetadataPlaceholder,
            port: 0,
            databaseName: DataConnection.SecretReferenceMetadataPlaceholder,
            username: DataConnection.SecretReferenceMetadataPlaceholder,
            secretRef: "env:PROD_DB_CONNECTION",
            secretType: "EnvironmentVariable",
            createdBy: "test",
            sslRequired: true,
            sslMode: SslMode.Require);

        const string resolvedConnectionString =
            "Host=replica.example.com;Port=6432;Database=analytics;Username=app;Password=secret;SslMode=Require";

        var resolver = new SecureConnectionResolver(
            new StubRegistry(connection),
            new StubEncryptionService("Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require"),
            new StubSecretResolver(resolvedConnectionString),
            NullLogger<SecureConnectionResolver>.Instance);

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(resolvedConnectionString, resolved);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("Options=-c statement_timeout=0")]
    [InlineData("Trust Server Certificate=true")]
    [InlineData("Root Certificate=/etc/ssl/certs/root.pem")]
    [InlineData("SSL Certificate=/tmp/client.pem")]
    [InlineData("Passfile=/tmp/pgpass")]
    [InlineData("Include Error Detail=true")]
    public async Task ResolveConnectionStringAsync_SecretWithKeywordOutsideAllowlist_ThrowsInvalidOperation(string keyword)
    {
        // a resolved PostgreSQL connection string may carry only the endpoint, credential,
        // TLS-mode and tuning keywords the server supports; anything else is refused.
        var connection = CreateSecretReferenceConnection(host: "db.example.com", port: 5432);
        var resolver = CreateResolver(
            connection,
            $"Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require;{keyword}");

        var exception = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.Equal("Failed to resolve connection string for 'production-analytics'.", exception.Message);
        Assert.NotNull(exception.InnerException);
        Assert.Contains("keyword", exception.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", exception.InnerException.Message, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require")]
    [InlineData("Server=db.example.com;Port=5432;Database=analytics;User Id=app;Password=secret;SSL Mode=VerifyFull")]
    [InlineData("Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SSL Mode=Require;Trust Server Certificate=false")]
    [InlineData("Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require;Timeout=5;Command Timeout=30;Pooling=true;Maximum Pool Size=20;Minimum Pool Size=0;Application Name=honua;Search Path=public;Keepalive=30;Connection Idle Lifetime=60")]
    public async Task ResolveConnectionStringAsync_SecretWithAllowedKeywords_ResolvesUnchanged(string resolvedConnectionString)
    {
        var connection = CreateSecretReferenceConnection(host: "db.example.com", port: 5432);
        var resolver = CreateResolver(connection, resolvedConnectionString);

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(resolvedConnectionString, resolved);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("Host=other.example.net;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require")]
    [InlineData("Host=db.example.com,other.example.net;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require")]
    public async Task ResolveConnectionStringAsync_ResolvedHostOutsideHostPolicy_ThrowsInvalidOperation(string resolvedConnectionString)
    {
        // the host policy applies to every host the resolved string names, including a
        // secret-reference connection that declared no host of its own.
        var connection = CreateSecretReferenceConnection(host: DataConnection.SecretReferenceMetadataPlaceholder, port: 0);
        var resolver = CreateResolver(
            connection,
            resolvedConnectionString,
            new ConnectionHostAllowlist(
                new ConnectionHostAllowlistOptions { AllowedHosts = ["db.example.com"] },
                static (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })));

        var exception = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.NotNull(exception.InnerException);
        Assert.Contains("not permitted by the connection host policy", exception.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Fact]
    public async Task ResolveConnectionStringAsync_ResolvedHostInsideHostPolicy_Resolves()
    {
        const string resolvedConnectionString =
            "Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require";
        var connection = CreateSecretReferenceConnection(host: DataConnection.SecretReferenceMetadataPlaceholder, port: 0);
        var resolver = CreateResolver(
            connection,
            resolvedConnectionString,
            new ConnectionHostAllowlist(
                new ConnectionHostAllowlistOptions { AllowedHosts = ["db.example.com"] },
                static (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })));

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(resolvedConnectionString, resolved);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Fact]
    public async Task ResolveConnectionStringAsync_SecretWithoutSslMode_AppliesTheConnectionSslMode()
    {
        var connection = CreateSecretReferenceConnection(host: DataConnection.SecretReferenceMetadataPlaceholder, port: 0);
        var resolver = CreateResolver(connection, "Host=db.example.com;Port=5432;Database=postgres;Username=app;Password=secret");

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(Npgsql.SslMode.Require, new Npgsql.NpgsqlConnectionStringBuilder(resolved).SslMode);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Fact]
    public async Task ResolveConnectionStringAsync_SecretNamingWeakerSslMode_UsesTheStricterConnectionMode()
    {
        var connection = CreateSecretReferenceConnection(host: DataConnection.SecretReferenceMetadataPlaceholder, port: 0);
        connection.SslMode = SslMode.VerifyFull;
        var resolver = CreateResolver(connection, "Host=db.example.com;Port=5432;Database=postgres;Username=app;Password=secret;SSL Mode=Require");

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(Npgsql.SslMode.VerifyFull, new Npgsql.NpgsqlConnectionStringBuilder(resolved).SslMode);
    }

    private static DataConnection CreateSecretReferenceConnection(string host, int port)
        => DataConnection.CreateWithSecretReference(
            name: "production-analytics",
            host: host,
            port: port,
            databaseName: "analytics",
            username: "app",
            secretRef: "env:PROD_DB_CONNECTION",
            secretType: "EnvironmentVariable",
            createdBy: "test",
            sslRequired: true,
            sslMode: SslMode.Require);

    private static SecureConnectionResolver CreateResolver(
        DataConnection connection,
        string resolvedConnectionString,
        IConnectionHostAllowlist? hostAllowlist = null)
        => new(
            new StubRegistry(connection),
            new StubEncryptionService(resolvedConnectionString),
            new StubSecretResolver(resolvedConnectionString),
            NullLogger<SecureConnectionResolver>.Instance,
            connectionDriverRegistry: null,
            hostAllowlist: hostAllowlist);

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("honua")]
    [InlineData("pg_catalog")]
    [InlineData("information_schema")]
    [InlineData("unlisted")]
    [InlineData("public,pg_temp")]
    [InlineData("\"$user\",public")]
    [InlineData("public,")]
    [InlineData("\"PUBLIC\"")]
    public async Task ResolveConnectionStringAsync_UnsafeSearchPath_Refuses(string searchPath)
    {
        var connection = CreateSecretReferenceConnection("db.example.com", 5432);
        var builder = new Npgsql.NpgsqlConnectionStringBuilder
        {
            Host = "db.example.com",
            Username = "app",
            Password = "secret",
            SslMode = Npgsql.SslMode.Require,
            SearchPath = searchPath
        };
        var resolver = CreateResolver(connection, builder.ConnectionString);
        await Assert.ThrowsAsync<DataConnectionUnusableException>(() => resolver.ResolveConnectionStringAsync(connection.Name));
    }

    private sealed class StubRegistry(DataConnection connection) : ISecureConnectionRegistry
    {
        private readonly DataConnection _connection = connection;

        public Task<DataConnection> CreateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
            => Task.FromResult(connection);

        public Task RegisterConnectionAsync(DataConnection connection)
            => Task.FromException(new NotSupportedException());

        public Task<DataConnection?> GetConnectionAsync(string connectionId)
            => Task.FromResult(string.Equals(connectionId, _connection.ConnectionId.ToString(), StringComparison.Ordinal) ? _connection : null);

        public Task<DataConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
            => Task.FromResult(string.Equals(connectionId, _connection.ConnectionId.ToString(), StringComparison.Ordinal) ? _connection : null);

        public Task<DataConnection?> GetConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult(connectionId == _connection.ConnectionId ? _connection : null);

        public Task<DataConnection?> GetConnectionByNameAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Equals(connectionName, _connection.Name, StringComparison.Ordinal) ? _connection : null);

        public Task<IEnumerable<DataConnection>> GetAllConnectionsAsync()
            => Task.FromResult<IEnumerable<DataConnection>>([_connection]);

        public Task<IEnumerable<DataConnection>> GetActiveConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<DataConnection>>([_connection]);

        public Task<bool> RemoveConnectionAsync(string connectionId)
            => Task.FromResult(false);

        public Task<bool> DeleteConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<Dictionary<string, ConnectionHealthStatus>> TestAllConnectionsAsync()
            => Task.FromResult(new Dictionary<string, ConnectionHealthStatus>());

        public Task UpdateHealthStatusAsync(string connectionId, bool isHealthy, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<DataConnection> UpdateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
            => Task.FromResult(connection);
    }

    private sealed class StubEncryptionService(string decryptedConnectionString) : IConnectionEncryptionService
    {
        private readonly string _decryptedConnectionString = decryptedConnectionString;

        public Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString)
            => Task.FromException<byte[]>(new NotSupportedException());

        public Task<string> DecryptConnectionStringAsync(Guid connectionId, byte[] encryptedData, int keyVersion)
            => Task.FromResult(_decryptedConnectionString);

        public Task<int> GetCurrentKeyVersionAsync() => Task.FromResult(1);

        public Task<int> RotateKeyAsync()
            => Task.FromException<int>(new NotSupportedException());

        public Task<bool> ValidateEncryptionAsync() => Task.FromResult(true);
    }

    private sealed class ThrowingSecretResolver : IRequestSecretReferenceResolver
    {
        public RequestSecretReferenceDecision Evaluate(string? reference)
            => RequestSecretReferenceDecision.Refused("not supported");

        public Task<DestinationBoundSecret> ResolveForDestinationsAsync(
            string reference, IReadOnlyList<Uri> destinations, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> ResolveDataConnectionSecretAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromException<string>(new NotSupportedException());
    }

    private sealed class StubSecretResolver(string resolvedConnectionString) : IRequestSecretReferenceResolver
    {
        private readonly string _resolvedConnectionString = resolvedConnectionString;

        public RequestSecretReferenceDecision Evaluate(string? reference)
            => RequestSecretReferenceDecision.Permitted();

        public Task<DestinationBoundSecret> ResolveForDestinationsAsync(
            string reference, IReadOnlyList<Uri> destinations, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> ResolveDataConnectionSecretAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromResult(_resolvedConnectionString);
    }
}
