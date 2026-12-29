// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed partial class PostgresStorageMappedFeatureReaderVersionCapabilityTests
{
    private const string ManagedConnection = "Host=localhost;Port=5432;Database=managed;Username=capability_test";
    private static readonly FeatureStorageMapping ManagedMapping = new("features", SchemaName: "honua",
        PrimaryKeyColumn: "objectid", GeometryColumn: "geometry", AttributesColumn: "attributes",
        LayerDiscriminatorColumn: "layer_id", LayerDiscriminatorValue: 7);

    [Fact]
    public void ReturnsStorageSnapshots_OnlyForFullSourceRows()
    {
        var (managed, _) = CreateReader(ManagedMapping);
        var (source, _) = CreateReader(ManagedMapping with { TableName = "external_features" });
        var query = new FeatureQuery { Limit = 1, PublicIdAttributeName = "id", SpatialReferenceSrid = 4326 };

        source.ReturnsStorageSnapshots(query).Should().BeTrue();
        managed.ReturnsStorageSnapshots(query).Should().BeFalse();
        source.ReturnsStorageSnapshots(query with { OutFields = ["id"] }).Should().BeFalse();
        source.ReturnsStorageSnapshots(query with { OutputSrid = 3857 }).Should().BeFalse();
        source.ReturnsStorageSnapshots(query with { ExcludeGeometry = true }).Should().BeFalse();
        source.ReturnsStorageSnapshots(query with { EnforcedMaskedFields = ["name"] }).Should().BeFalse();
    }

    [Theory]
    [InlineData("managed", true)]
    [InlineData("source-managed", true)]
    [InlineData("table", false)]
    [InlineData("external-schema", false)]
    [InlineData("case-distinct-schema", false)]
    [InlineData("source-table", false)]
    [InlineData("primary-key", false)]
    [InlineData("attributes", false)]
    [InlineData("discriminator", false)]
    [InlineData("missing-layer", false)]
    [InlineData("geometry", false)]
    [InlineData("nonspatial", true)]
    public async Task MappingCapability_AgreesWithBranchReadGuard(string shape, bool expected)
    {
        var sourceOptions = new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "true" };
        var mapping = shape switch
        {
            "source-managed" => ManagedMapping with { ProviderOptions = sourceOptions },
            "table" => ManagedMapping with { TableName = "external_features" },
            "external-schema" => ManagedMapping with { SchemaName = "external" },
            "case-distinct-schema" => ManagedMapping with { SchemaName = "Honua" },
            "source-table" => ManagedMapping with { TableName = "external_features", ProviderOptions = sourceOptions },
            "primary-key" => ManagedMapping with { PrimaryKeyColumn = "fid" },
            "attributes" => ManagedMapping with { AttributesColumn = "properties" },
            "discriminator" => ManagedMapping with { LayerDiscriminatorColumn = "collection_id" },
            "missing-layer" => ManagedMapping with { LayerDiscriminatorValue = null },
            "geometry" => ManagedMapping with { GeometryColumn = "shape" },
            "nonspatial" => ManagedMapping with { GeometryColumn = null },
            _ => ManagedMapping
        };
        var (reader, connectionProvider) = CreateReader(mapping);
        (await reader.SupportsBranchVersioningAsync()).Should().Be(expected);
        (await reader.SupportsManagedWritesAsync(7)).Should().Be(expected);
        (await reader.SupportsManagedWritesAsync(8)).Should().BeFalse();
        if (!expected)
        {
            var read = () => reader.QueryAsync(7, new FeatureQuery
            {
                VersionContext = new VersionContext { VersionId = Guid.NewGuid() }
            });
            await read.Should().ThrowAsync<NotSupportedException>();
        }
        AssertNoDatabaseOpened(connectionProvider);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("placeholder", true)]
    [InlineData("empty-id-stale", true)]
    [InlineData("equivalent-plain", true)]
    [InlineData("external-plain", false)]
    [InlineData("equivalent-encrypted", true)]
    [InlineData("external-encrypted", false)]
    [InlineData("unresolved-encrypted", false)]
    [InlineData("secret-reference", false)]
    [InlineData("malformed", false)]
    [InlineData("decrypt-failed", false)]
    public async Task ConnectionCapability_UsesCanonicalResolutionWithoutOpeningDatabase(string binding, bool expected)
    {
        const string external = "Host=localhost;Port=5432;Database=external;Username=capability_test";
        var connection = binding switch
        {
            "none" => null,
            "placeholder" => new DataConnection { Id = "managed-placeholder", IsEncrypted = false },
            "empty-id-stale" => new DataConnection { Id = "", IsEncrypted = true, EncryptedConnectionString = [1] },
            "equivalent-plain" => new DataConnection
            {
                Id = "explicit-managed",
                IsEncrypted = false,
                ConnectionString = "Username=capability_test;Database=managed;Port=5432;Host=localhost"
            },
            "external-plain" => new DataConnection { Id = "external", IsEncrypted = false, ConnectionString = external },
            "secret-reference" => new DataConnection { Id = "external-secret", SecretRef = "test://unresolved", IsEncrypted = false },
            "malformed" => new DataConnection { Id = "malformed", ConnectionString = "not a connection string", IsEncrypted = false },
            _ => new DataConnection { Id = "encrypted", IsEncrypted = true, EncryptedConnectionString = [1], EncryptionKeyVersion = 2 }
        };
        var encryption = Substitute.For<IConnectionEncryptionService>();
        encryption.DecryptConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<byte[]>(), Arg.Any<int>()).Returns(
            binding switch
            {
                "equivalent-encrypted" => Task.FromResult(ManagedConnection),
                "external-encrypted" => Task.FromResult(external),
                "decrypt-failed" => Task.FromException<string>(new CryptographicException("Test decryption failed")),
                _ => Task.FromResult(string.Empty)
            });
        var (reader, connectionProvider) = CreateReader(ManagedMapping, connection, encryption);
        (await reader.SupportsBranchVersioningAsync()).Should().Be(expected);
        (await reader.SupportsManagedWritesAsync(7)).Should().Be(expected);
        (await reader.SupportsManagedWritesAsync(8)).Should().BeFalse();
        AssertNoDatabaseOpened(connectionProvider);
    }

    [Fact]
    public async Task CapabilityResolution_PreservesCancellation()
    {
        var (reader, _) = CreateReader(ManagedMapping);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var resolve = () => reader.SupportsBranchVersioningAsync(cancellation.Token);
        await resolve.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SupportsBranchVersioningAsync_WhenRelationLookupThrowsNpgsqlException_PropagatesException()
    {
        var (reader, provider) = CreateReader(ManagedMapping with { SchemaName = null });
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns<Task<System.Data.Common.DbConnection>>(_ => Task.FromException<System.Data.Common.DbConnection>(
                new NpgsqlException("connection timeout")));

        var act = () => reader.SupportsBranchVersioningAsync();

        await act.Should().ThrowAsync<NpgsqlException>();
    }

    [Fact]
    public async Task SupportsManagedWritesAsync_WhenGlobalIdIndexLookupThrowsNpgsqlException_PropagatesException()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new() { Id = "gid-layer", Name = "gid-layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new() { Name = "globalid", Type = MetadataV2FieldType.Uuid }],
            Editing = new() { GlobalIdField = "globalid" }
        };
        var (reader, provider) = CreateReader(ManagedMapping, resource: resource);
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns<Task<System.Data.Common.DbConnection>>(_ => Task.FromException<System.Data.Common.DbConnection>(
                new NpgsqlException("failover")));

        var act = () => reader.SupportsManagedWritesAsync(7);

        await act.Should().ThrowAsync<NpgsqlException>();
    }

    private static (PostgresStorageMappedFeatureReader Reader, IAdoNetDatabaseConnectionProvider ConnectionProvider) CreateReader(
        FeatureStorageMapping mapping, DataConnection? connection = null, IConnectionEncryptionService? encryption = null,
        MetadataV2Object? resource = null)
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.GetConnectionString().Returns(ManagedConnection);
        var pool = new DefaultObjectPoolProvider().Create(
            new Honua.Core.Features.Infrastructure.ServiceRegistration.DictionaryPooledObjectPolicy());
        return (new PostgresStorageMappedFeatureReader(provider, pool, resource ?? new MetadataV2Object(), mapping,
            connection, encryption, readSecurity: new(null, null, null, null), managedFeatureSchema: "honua"), provider);
    }

    private static void AssertNoDatabaseOpened(IAdoNetDatabaseConnectionProvider provider)
        => provider.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name != "GetConnectionString",
            "capability discovery resolves connection identity but never opens a connection or queries feature rows");
}
