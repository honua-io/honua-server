// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// Each request builds its own reader, so every test reads through a new reader per read.
[Collection("Database")]
public sealed class PostgresCredentialUnwrapReuseIntegrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly DateTime Registered = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private string _sourceString = null!;

    public async Task InitializeAsync()
    {
        _sourceString = await fixture.CreateIsolatedDatabaseAsync(nameof(PostgresCredentialUnwrapReuseIntegrationTests));
        await using var connection = new NpgsqlConnection(_sourceString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE TABLE public.reuse_probe (id bigint PRIMARY KEY, name text);
            INSERT INTO public.reuse_probe VALUES (7, 'source database');
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => fixture.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(_sourceString).Database!);

    [IntegrationTest]
    public async Task WithTheWindowOff_EveryReadUnwrapsTheCredential()
    {
        using var harness = new Harness(fixture.DataSource, reuseSeconds: 0);
        var encryption = Encryption();

        await ReadAsync(harness, Binding(), encryption);
        await ReadAsync(harness, Binding(), encryption);

        await ReceivedUnwrapsAsync(encryption, 2);
    }

    [IntegrationTest]
    public async Task WithinTheWindow_ReadsReuseThePool_ThenUnwrapAgain()
    {
        using var harness = new Harness(fixture.DataSource, reuseSeconds: 5);
        var encryption = Encryption();

        await ReadAsync(harness, Binding(), encryption);
        harness.Clock.Advance(TimeSpan.FromSeconds(4));
        await ReadAsync(harness, Binding(), encryption);
        await ReceivedUnwrapsAsync(encryption, 1);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await ReadAsync(harness, Binding(), encryption);
        await ReceivedUnwrapsAsync(encryption, 2);
    }

    [IntegrationTest]
    public async Task ChangedRegistration_AlwaysUnwraps()
    {
        using var harness = new Harness(fixture.DataSource, reuseSeconds: 5);
        var encryption = Encryption();
        await ReadAsync(harness, Binding(), encryption);

        var rotatedCiphertext = Binding();
        rotatedCiphertext.EncryptedConnectionString = [9, 9, 9];
        await ReadAsync(harness, rotatedCiphertext, encryption);
        await ReceivedUnwrapsAsync(encryption, 2);

        var edited = Binding();
        edited.UpdatedAt = Registered.AddMinutes(1);
        await ReadAsync(harness, edited, encryption);
        await ReceivedUnwrapsAsync(encryption, 3);

        var otherTenant = Binding();
        otherTenant.TenantId = "tenant-b";
        await ReadAsync(harness, otherTenant, encryption);
        await ReceivedUnwrapsAsync(encryption, 4);
    }

    [IntegrationTest]
    public async Task InactiveConnection_IsRefusedEvenInsideTheWindow()
    {
        using var harness = new Harness(fixture.DataSource, reuseSeconds: 5);
        var encryption = Encryption();
        await ReadAsync(harness, Binding(), encryption);

        var inactive = Binding();
        inactive.IsActive = false;
        var read = () => ReadAsync(harness, inactive, encryption);

        await read.Should().ThrowAsync<Honua.Core.Exceptions.DataConnectionInactiveException>();
    }

    [IntegrationTest]
    public async Task RetiredConnection_UnwrapsAgain()
    {
        using var harness = new Harness(fixture.DataSource, reuseSeconds: 5);
        var encryption = Encryption();
        var binding = Binding();
        await ReadAsync(harness, binding, encryption);

        harness.Cache.RetireConnection(Guid.Parse(binding.Id), "registered");
        await ReadAsync(harness, Binding(), encryption);

        await ReceivedUnwrapsAsync(encryption, 2);
    }

    private static DataConnection Binding() => new()
    {
        Id = "0d7c1f5e-6a55-4d0c-9a47-6f1f5d0b8a11",
        ConnectionId = Guid.Parse("0d7c1f5e-6a55-4d0c-9a47-6f1f5d0b8a11"),
        TenantId = "tenant-a",
        IsEncrypted = true,
        EncryptedConnectionString = [1, 2, 3],
        EncryptionKeyVersion = 2,
        UpdatedAt = Registered
    };

    private IConnectionEncryptionService Encryption()
    {
        var encryption = Substitute.For<IConnectionEncryptionService>();
        encryption.DecryptConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<byte[]>(), Arg.Any<int>())
            .Returns(_ => Task.FromResult(_sourceString));
        return encryption;
    }

    private static Task<string> ReceivedUnwrapsAsync(IConnectionEncryptionService encryption, int count)
        => encryption.Received(count).DecryptConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<byte[]>(), Arg.Any<int>());

    private static async Task ReadAsync(Harness harness, DataConnection binding, IConnectionEncryptionService encryption)
    {
        var reader = new PostgresStorageMappedFeatureReader(harness.Primary,
            new DefaultObjectPoolProvider().Create(new Honua.Core.Features.Infrastructure.ServiceRegistration.DictionaryPooledObjectPolicy()),
            new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "reuse-probe", Name = "reuse-probe" },
                SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
            },
            new FeatureStorageMapping("reuse_probe", SchemaName: "public", PrimaryKeyColumn: "id", GeometryColumn: null),
            binding, encryption, readSecurity: new(null, null, null, null), boundConnectionProvider: harness.Bound);
        var page = await reader.QueryPageAsync(1, new FeatureQuery { Limit = 1 });
        page.Items.Should().ContainSingle().Which.Attributes["name"].Should().Be("source database");
    }

    private sealed class Harness : IDisposable
    {
        public readonly Clock Clock = new();
        public readonly SecureConnectionDataSourceCache Cache;
        public readonly CachingDatabaseConnectionProvider Primary;
        public readonly PostgresBoundConnectionProvider Bound;

        public Harness(NpgsqlDataSource defaultSource, int reuseSeconds)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Limits:Connections:MinConnectionPoolSize"] = "0",
                ["Limits:Connections:CredentialUnwrapReuseSeconds"] = reuseSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).Build();
            Cache = new SecureConnectionDataSourceCache(configuration, timeProvider: Clock);
            Primary = new CachingDatabaseConnectionProvider(defaultSource, NullLogger<CachingDatabaseConnectionProvider>.Instance);
            Bound = new PostgresBoundConnectionProvider(Cache, Primary);
        }

        public void Dispose()
        {
            Primary.Dispose();
            Cache.Dispose();
        }
    }

    // Only the reuse window reads this clock. Pool pruning keeps its real timer.
    private sealed class Clock : TimeProvider
    {
        private long _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _elapsed);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _elapsed, duration.Ticks);
    }
}
