// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.UnitTests.Features.Security;

[Protocol(TestProtocols.Admin)]
public sealed class ManagedImportConnectionBootstrapTests
{
    private const string Password = "super-secret-db-password";

    private const string ConnectionString =
        "Host=postgres;Port=5432;Database=honua;Username=honua_app;Password=" + Password + ";SSL Mode=Require";

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_FreshInstall_RegistersManagedDatabaseWithoutExposingPassword()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var encryption = new RecordingEncryption();
        var bootstrap = CreateBootstrap(registry, encryption, ConnectionString);

        await bootstrap.EnsureAsync();

        var listed = (await registry.GetActiveConnectionsAsync()).ToArray();
        listed.Should().ContainSingle();
        var connection = listed[0];
        connection.ConnectionId.Should().Be(ManagedImportConnectionBootstrap.ConnectionId);
        connection.Name.Should().Be(ManagedImportConnectionBootstrap.ConnectionName);
        connection.Host.Should().Be("postgres");
        connection.Port.Should().Be(5432);
        connection.DatabaseName.Should().Be("honua");
        connection.Username.Should().Be("honua_app");
        connection.NormalizedProvider.Should().Be(DataProviderNames.Postgis);
        connection.CreatedBy.Should().Be("system");
        connection.SslRequired.Should().BeTrue();
        PublicFields(connection).Should().NotContain(Password);
        encryption.Decrypt(connection).Should().Be(ConnectionString);
        connection.EncryptedConnectionString.Should().NotEqual(Encoding.UTF8.GetBytes(ConnectionString));
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_CalledTwice_KeepsOneStableConnection()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var bootstrap = CreateBootstrap(registry, new RecordingEncryption(), ConnectionString);

        await bootstrap.EnsureAsync();
        await bootstrap.EnsureAsync();

        var listed = await registry.GetActiveConnectionsAsync();
        listed.Should().ContainSingle();
        listed.Single().ConnectionId.Should().Be(ManagedImportConnectionBootstrap.ConnectionId);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_ExistingMatchingConnection_DoesNotAddAnother()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var existing = DataConnection.CreateWithEncryptedCredentials(
            "customer postgis",
            "postgres",
            5432,
            "honua",
            "honua_app",
            Encoding.UTF8.GetBytes("already"),
            1,
            "operator",
            sslRequired: true,
            sslMode: SslMode.Require);
        await registry.CreateConnectionAsync(existing);

        await CreateBootstrap(registry, new RecordingEncryption(), ConnectionString).EnsureAsync();

        var listed = await registry.GetActiveConnectionsAsync();
        listed.Should().ContainSingle();
        listed.Single().Name.Should().Be("customer postgis");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_MissingOrAmbiguousConnectionString_LeavesRegistryEmpty()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var encryption = new RecordingEncryption();

        await CreateBootstrap(registry, encryption, connectionString: null).EnsureAsync();
        await CreateBootstrap(registry, encryption, "Host=db-a,db-b;Database=honua;Username=honua_app").EnsureAsync();
        await CreateBootstrap(registry, encryption, "this is not a connection string").EnsureAsync();

        (await registry.GetActiveConnectionsAsync()).Should().BeEmpty();
        encryption.EncryptCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void RegisteredFactory_ResolvesThroughDependencyInjection()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ISecureConnectionRegistry>(new InMemorySecureConnectionRegistry());
        services.AddSingleton<ILogger<ManagedImportConnectionBootstrap>>(
            NullLogger<ManagedImportConnectionBootstrap>.Instance);
        services.AddManagedImportConnectionBootstrap();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetService<ManagedImportConnectionBootstrap>().Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_SecretReference_RegistersTheResolvedConnection()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var encryption = new RecordingEncryption();
        var cache = new PostgresConnectionStringCache("aws:secretsmanager:honua/db", new StaticSecretResolver(ConnectionString));
        var bootstrap = CreateResolvingBootstrap(registry, encryption, cache);

        await bootstrap.EnsureAsync();

        var listed = (await registry.GetActiveConnectionsAsync()).ToArray();
        listed.Should().ContainSingle();
        listed[0].Host.Should().Be("postgres");
        PublicFields(listed[0]).Should().NotContain(Password);
        encryption.EncryptCalls.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_InactiveNamesake_BecomesTheManagedDatabase()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var retired = await SeedAsync(registry, new SeedRow(ManagedImportConnectionBootstrap.ConnectionName, "old-host", false));

        await CreateBootstrap(registry, new RecordingEncryption(), ConnectionString).EnsureAsync();

        var listed = (await registry.GetActiveConnectionsAsync()).ToArray();
        listed.Should().ContainSingle();
        listed[0].ConnectionId.Should().Be(retired.ConnectionId);
        listed[0].Host.Should().Be("postgres");
        PublicFields(listed[0]).Should().NotContain(Password);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task Ensure_ActiveDifferentNamesake_RegistersUnderTheFallbackName()
    {
        var registry = new InMemorySecureConnectionRegistry();
        var customer = await SeedAsync(registry, new SeedRow(ManagedImportConnectionBootstrap.ConnectionName, "customer-host", true));

        await CreateBootstrap(registry, new RecordingEncryption(), ConnectionString).EnsureAsync();

        var listed = (await registry.GetActiveConnectionsAsync()).ToArray();
        listed.Should().HaveCount(2);
        listed.Should().Contain(connection => connection.ConnectionId == customer.ConnectionId && connection.Host == "customer-host");
        listed.Should().Contain(connection =>
            connection.Name == ManagedImportConnectionBootstrap.FallbackName && connection.Host == "postgres");
    }

    private static ManagedImportConnectionBootstrap CreateBootstrap(
        InMemorySecureConnectionRegistry registry,
        RecordingEncryption encryption,
        string? connectionString)
    {
        var values = new Dictionary<string, string?>();
        if (connectionString is not null)
        {
            values["ConnectionStrings:DefaultConnection"] = connectionString;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ManagedImportConnectionBootstrap(configuration, registry, new BootstrapServices(encryption));
    }

    private static ManagedImportConnectionBootstrap CreateResolvingBootstrap(
        InMemorySecureConnectionRegistry registry,
        RecordingEncryption encryption,
        PostgresConnectionStringCache cache)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "aws:secretsmanager:honua/db",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ManagedImportConnectionBootstrap(configuration, registry, new BootstrapServices(encryption, cache));
    }

    private readonly record struct SeedRow(string Name, string Host, bool Active);

    private static async Task<DataConnection> SeedAsync(InMemorySecureConnectionRegistry registry, SeedRow row)
    {
        var connection = DataConnection.CreateWithEncryptedCredentials(
            row.Name,
            row.Host,
            5432,
            "other",
            "other_user",
            Encoding.UTF8.GetBytes("stored"),
            1,
            "operator",
            sslRequired: true,
            sslMode: SslMode.Require);
        connection.IsActive = row.Active;
        await registry.CreateConnectionAsync(connection);
        return connection;
    }

    private static string PublicFields(DataConnection connection)
        => string.Join('\n', connection.Name, connection.Description, connection.Host, connection.DatabaseName, connection.Username, connection.CreatedBy);

    private sealed class BootstrapServices(RecordingEncryption encryption, PostgresConnectionStringCache? cache = null) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(ILogger<ManagedImportConnectionBootstrap>))
            {
                return NullLogger<ManagedImportConnectionBootstrap>.Instance;
            }

            if (serviceType == typeof(IConnectionEncryptionService))
            {
                return encryption;
            }

            if (serviceType == typeof(PostgresConnectionStringCache))
            {
                return cache;
            }

            return null;
        }
    }

    private sealed class StaticSecretResolver(string resolved) : IConnectionSecretResolver
    {
        public string ProviderName => "test";

        public bool CanResolve(string secretKey) => secretKey.StartsWith("aws:", StringComparison.Ordinal);

        public Task<string?> ResolveSecretAsync(string secretKey, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(resolved);

        public Task<string> ResolveConnectionStringAsync(string connectionStringTemplate, CancellationToken cancellationToken = default)
            => Task.FromResult(resolved);
    }

    private sealed class RecordingEncryption : IConnectionEncryptionService
    {
        public int EncryptCalls { get; private set; }

        public Task<byte[]> EncryptConnectionStringAsync(string connectionString)
        {
            EncryptCalls++;
            return Task.FromResult(new byte[] { 1 }.Concat(Encoding.UTF8.GetBytes(connectionString)).ToArray());
        }

        public string Decrypt(DataConnection connection)
            => DecryptConnectionStringAsync(connection.EncryptedConnectionString, connection.EncryptionKeyVersion).Result;

        public Task<string> DecryptConnectionStringAsync(byte[] encryptedData, int keyVersion)
            => Task.FromResult(Encoding.UTF8.GetString(encryptedData.AsSpan(1)));

        public Task<int> GetCurrentKeyVersionAsync() => Task.FromResult(3);

        public Task<bool> ValidateEncryptionAsync() => Task.FromResult(true);

        public Task<int> RotateKeyAsync() => Task.FromResult(3);
    }
}
