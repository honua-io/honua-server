// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.SqlServer;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SqlServerProviderResolutionTests
{
    private const int LayerId = 1;

    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.SqlServer, "dbo.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        AttributeFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
    };

    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mssql")]
    [InlineData("SqlServer")]
    public void Registry_ResolvesProviderByCanonicalNameAndAliases(string providerName)
    {
        var sqlProvider = CreateSqlServerStore();
        var registry = new FeatureDataProviderRegistry([sqlProvider]);

        Assert.True(registry.TryGetProvider(providerName, out var resolved));
        Assert.Same(sqlProvider, resolved);
    }

    [Fact]
    public void Capabilities_AreReadOnlyWithStreamingDisabled()
    {
        var provider = CreateSqlServerStore();

        var caps = provider.Capabilities;

        Assert.Equal(DataProviderNames.SqlServer, provider.ProviderName);
        Assert.True(caps.SupportsQuery);
        Assert.True(caps.SupportsCount);
        Assert.True(caps.SupportsExtent);
        Assert.False(caps.SupportsStatistics);
        Assert.Equal(FeatureProviderEditCapabilities.ReadOnly, caps.Edits);
        Assert.False(caps.Outputs.SupportsStreamingGeoJson);
        Assert.False(caps.Outputs.SupportsNativeMvt);
        Assert.False(caps.Outputs.SupportsNativeFlatGeobuf);
        Assert.False(caps.Outputs.SupportsNativeGeobuf);
        Assert.False(caps.Outputs.SupportsNativeGml);
        Assert.Null(provider.Writer);
    }

    [Fact]
    public async Task GetEstimatesAsync_WithPermanentFilterConfigured_ThrowsNotSupportedException()
    {
        // GetEstimatesAsync was missing the EnsureNoPermanentFilterAsync
        // guard that all other public read methods call. A permanent (row-visibility) filter
        // configured on a SQL Server layer must block estimates just as it blocks queries.
        var provider = CreateSqlServerStore(v2Provider: new StubV2Provider(LayerId, permanentFilterExpression: "status = 'active'") { Locator = "dbo.stub_table" });

        var exception = await Assert.ThrowsAsync<NotSupportedException>(
            () => provider.Reader.GetEstimatesAsync(LayerId));

        Assert.Contains("permanent", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SQL Server", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetEstimatesAsync_WithoutPermanentFilter_DoesNotThrowFromGuard()
    {
        // When no permanent filter is configured the guard must pass through.
        // GetEstimatesAsync will still fail downstream (no binding), but the
        // guard itself must not interfere.
        var provider = CreateSqlServerStore(v2Provider: new StubV2Provider(LayerId, permanentFilterExpression: null) { Locator = "dbo.stub_table" });

        // Expect InvalidOperationException from the missing binding, NOT NotSupportedException.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.Reader.GetEstimatesAsync(LayerId));
    }

    [Fact]
    public async Task QueryStatistics_OnSqlServerProvider_Throws()
    {
        var provider = CreateSqlServerStore();
        var reader = provider.Reader;
        await Assert.ThrowsAsync<NotSupportedException>(
            () => reader.QueryStatisticsAsync(LayerId, new FeatureQuery()));
    }

    [Fact]
    public async Task DefaultReader_WithoutMetadataV2Binding_ThrowsClearError()
    {
        var provider = CreateSqlServerStore();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.Reader.CountAsync(LayerId, new FeatureQuery()));

        Assert.Contains("Metadata v2 provider binding", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateReaderForBinding_WithoutDataConnection_PassesNullDataConnection()
    {
        var factory = new RecordingConnectionFactory();
        var provider = CreateSqlServerStore(factory);
        var reader = ((IBindableFeatureDataProvider)provider)
            .CreateReaderForBinding(CreateBinding(provider, connection: null));

        Assert.NotSame(provider, reader);

        await Assert.ThrowsAsync<RecordingConnectionFactory.SentinelException>(
            () => reader.CountAsync(LayerId, new FeatureQuery()));

        Assert.True(factory.WasCalled);
        Assert.Null(factory.LastDataConnection);
    }

    [Fact]
    public async Task CreateReaderForBinding_WithDataConnection_PassesItToConnectionFactory()
    {
        var connectionId = Guid.NewGuid();
        var dataConnection = new DataConnection
        {
            ConnectionId = connectionId,
            Provider = DataProviderNames.SqlServer,
            Name = "secure",
            Host = "db.example",
            Port = 1433,
            DatabaseName = "spatial",
            Username = "reader"
        };

        var factory = new RecordingConnectionFactory();
        var provider = CreateSqlServerStore(factory);
        var reader = ((IBindableFeatureDataProvider)provider)
            .CreateReaderForBinding(CreateBinding(provider, dataConnection));

        Assert.NotSame(provider, reader);

        await Assert.ThrowsAsync<RecordingConnectionFactory.SentinelException>(
            () => reader.CountAsync(LayerId, new FeatureQuery()));

        Assert.NotNull(factory.LastDataConnection);
        Assert.Equal(connectionId, factory.LastDataConnection!.ConnectionId);
    }

    [Fact]
    public async Task EditEnabledAwsRead_RequiresThePrivateSecretResolver()
    {
        var binding = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.SqlServer,
            SecretType = "aws",
            Name = "rds",
            Host = "db.example",
            Port = 1433,
            DatabaseName = "spatial",
            Username = "reader"
        };
        var resolver = Substitute.For<ISecureConnectionResolver>();
        var failure = new InvalidOperationException("Private endpoint unavailable.");
        resolver.ResolvePrivateSqlServerSecretAsync(binding, CancellationToken.None).Returns(Task.FromException<string>(failure));
        var factory = new SqlServerConnectionFactory(Options.Create(new SqlServerOptions { EnableTransactionalEditing = true }), resolver);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.OpenAsync(binding, CancellationToken.None));

        Assert.Same(failure, actual);
        await resolver.DidNotReceive().ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CreateWriterForBinding_WithoutPrivateSecretsEndpoint_ReturnsNull()
    {
        var dataAccess = new SqlServerFeatureDataAccess(
            new ThrowingConnectionFactory(),
            Options.Create(new SqlServerOptions { EnableTransactionalEditing = true }),
            NullLogger<SqlServerFeatureDataAccess>.Instance)
        {
            HasPrivateSecretsEndpoint = () => false
        };
        var provider = new SqlServerFeatureStore(dataAccess, null, new LayerReadSecurityResolver(null, null, null, null));
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.SqlServer,
            IsActive = true,
            SecretType = "aws",
            SecretRef = "aws:secretsmanager:test"
        };

        var writer = provider.CreateWriterForBinding(CreateBinding(provider, connection));

        Assert.Null(writer);
    }

    [Fact]
    public void CreateWriterForBinding_WithPrivateSecretsEndpoint_ReturnsNonOutboxWriter()
    {
        var dataAccess = new SqlServerFeatureDataAccess(
            new ThrowingConnectionFactory(),
            Options.Create(new SqlServerOptions { EnableTransactionalEditing = true }),
            NullLogger<SqlServerFeatureDataAccess>.Instance)
        {
            HasPrivateSecretsEndpoint = () => true
        };
        var provider = new SqlServerFeatureStore(dataAccess, null, new LayerReadSecurityResolver(null, null, null, null));
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.SqlServer,
            IsActive = true,
            SecretType = "aws",
            SecretRef = "aws:secretsmanager:test"
        };

        var writer = provider.CreateWriterForBinding(CreateBinding(provider, connection));

        Assert.NotNull(writer);
        var outbox = Assert.IsAssignableFrom<Honua.Core.Features.Infrastructure.Events.Outbox.IOutboxCapabilityProvider>(writer);
        Assert.False(outbox.SupportsTransactionalOutbox);
    }

    [Fact]
    public async Task QueryRouter_RoutesSqlServerConnection_ThroughBindableSeam()
    {
        var connectionId = Guid.NewGuid();
        var dataConnection = new DataConnection
        {
            ConnectionId = connectionId,
            Provider = DataProviderNames.SqlServer,
            Name = "secure",
            Host = "db.example",
            Port = 1433,
            DatabaseName = "spatial",
            Username = "reader"
        };

        var factory = new RecordingConnectionFactory();
        var provider = CreateSqlServerStore(factory);
        var providerRegistry = new FeatureDataProviderRegistry([provider]);
        var router = new FeatureProviderQueryRouter(
            new FakeSecureConnectionRegistry(dataConnection),
            providerRegistry,
            DataProviderNames.SqlServer);
        var (snapshot, service, resource, publication) = CreateSnapshot(connectionId);

        var reader = await router.ResolveReaderAsync(
            snapshot,
            service,
            resource,
            publication,
            LayerId,
            FeatureProviderReadOperation.Count);

        Assert.NotSame(provider, reader);

        await Assert.ThrowsAsync<RecordingConnectionFactory.SentinelException>(
            () => reader.CountAsync(LayerId, new FeatureQuery()));

        Assert.NotNull(factory.LastDataConnection);
        Assert.Equal(connectionId, factory.LastDataConnection!.ConnectionId);
    }

    public static TheoryData<string> ReadOperations => new() { "get", "query", "ids", "count", "extent", "estimates" };

    [Theory]
    [MemberData(nameof(ReadOperations))]
    public async Task BoundReader_WithRowLevelSecurityPredicateResolved_RefusesReadBeforeConnecting(string operation)
    {
        var factory = new RecordingConnectionFactory();
        var readSecurity = new LayerReadSecurityResolver(
            v2Provider: null,
            filterExpressionService: null,
            new StubRowFilterSource(new Honua.Core.Queries.Filters.SqlFragment("region = @p0", ["west"])),
            new StubFieldMaskSource([]));
        var reader = CreateBoundReader(factory, readSecurity);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => InvokeReadAsync(reader, operation));

        Assert.Contains("row-level security", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SQL Server", exception.Message, StringComparison.Ordinal);
        Assert.False(factory.WasCalled);
    }

    [Theory]
    [MemberData(nameof(ReadOperations))]
    public async Task BoundReader_WithFieldMaskResolved_RefusesReadBeforeConnecting(string operation)
    {
        var factory = new RecordingConnectionFactory();
        var readSecurity = new LayerReadSecurityResolver(
            v2Provider: null,
            filterExpressionService: null,
            new StubRowFilterSource(null),
            new StubFieldMaskSource(["name"]));
        var reader = CreateBoundReader(factory, readSecurity);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => InvokeReadAsync(reader, operation));

        Assert.Contains("field-mask", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SQL Server", exception.Message, StringComparison.Ordinal);
        Assert.False(factory.WasCalled);
    }

    [Theory]
    [MemberData(nameof(ReadOperations))]
    public async Task BoundReader_WithNoPolicyResolved_ReadsAsBefore(string operation)
    {
        var factory = new RecordingConnectionFactory();
        var rowSource = new StubRowFilterSource(null);
        var maskSource = new StubFieldMaskSource([]);
        var readSecurity = new LayerReadSecurityResolver(v2Provider: null, filterExpressionService: null, rowSource, maskSource);
        var reader = CreateBoundReader(factory, readSecurity);

        // No policy resolves, so the read proceeds to the connection factory exactly as it
        // does without the resolver.
        await Assert.ThrowsAsync<RecordingConnectionFactory.SentinelException>(() => InvokeReadAsync(reader, operation));

        Assert.True(factory.WasCalled);
        Assert.Equal("res-parcels", rowSource.LastResourceId);
        Assert.Equal("res-parcels", maskSource.LastResourceId);
    }

    private static IFeatureReader CreateBoundReader(ISqlServerConnectionFactory factory, LayerReadSecurityResolver readSecurity)
    {
        var provider = CreateSqlServerStore(factory, readSecurity: readSecurity);
        return ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(CreateBinding(provider, connection: null));
    }

    private static Task InvokeReadAsync(IFeatureReader reader, string operation) => operation switch
    {
        "get" => reader.GetAsync(LayerId, 1),
        "query" => reader.QueryAsync(LayerId, new FeatureQuery()),
        "ids" => reader.QueryObjectIdsAsync(LayerId, new FeatureQuery()),
        "count" => reader.CountAsync(LayerId, new FeatureQuery()),
        "extent" => reader.GetExtentAsync(LayerId),
        "estimates" => reader.GetEstimatesAsync(LayerId),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
    };

    private static FeatureProviderBinding CreateBinding(SqlServerFeatureStore provider, DataConnection? connection)
        => Parcels.CreateBinding(provider, connection);

    private static ParcelsLayerSnapshot CreateSnapshot(Guid connectionId) => Parcels.CreateSnapshot(connectionId);

    private static SqlServerFeatureStore CreateSqlServerStore(
        ISqlServerConnectionFactory? factory = null,
        Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider? v2Provider = null,
        LayerReadSecurityResolver? readSecurity = null)
    {
        var dataAccess = new SqlServerFeatureDataAccess(
            factory ?? new ThrowingConnectionFactory(),
            Options.Create(new SqlServerOptions()),
            NullLogger<SqlServerFeatureDataAccess>.Instance);

        return new SqlServerFeatureStore(dataAccess, v2Provider, readSecurity ?? new LayerReadSecurityResolver(null, null, null, null));
    }

    private sealed class ThrowingConnectionFactory : ISqlServerConnectionFactory
    {
        public Task<Microsoft.Data.SqlClient.SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
            => OpenAsync(connection, cancellationToken);

        public Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Connection access not expected in resolution tests.");
    }

    private sealed class RecordingConnectionFactory : ISqlServerConnectionFactory
    {
        public DataConnection? LastDataConnection { get; private set; }

        public bool WasCalled { get; private set; }

        public Task<Microsoft.Data.SqlClient.SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
            => OpenAsync(connection, cancellationToken);

        public Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            WasCalled = true;
            LastDataConnection = dataConnection;
            throw new SentinelException();
        }

        public sealed class SentinelException : Exception
        {
        }
    }

    private sealed class FakeSecureConnectionRegistry(DataConnection connection) : ISecureConnectionRegistry
    {
        public Task<DataConnection?> GetConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult<DataConnection?>(connection.ConnectionId == connectionId ? connection : null);

        public Task<DataConnection?> GetConnectionAsync(string connectionId)
            => Guid.TryParse(connectionId, out var id)
                ? GetConnectionAsync(id)
                : Task.FromResult<DataConnection?>(null);

        public Task<DataConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
            => GetConnectionAsync(connectionId);

        public Task<DataConnection?> GetConnectionByNameAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult<DataConnection?>(null);

        public Task<DataConnection> CreateConnectionAsync(DataConnection conn, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task RegisterConnectionAsync(DataConnection conn) => throw new NotSupportedException();

        public Task<IEnumerable<DataConnection>> GetAllConnectionsAsync()
            => Task.FromResult<IEnumerable<DataConnection>>([connection]);

        public Task<bool> RemoveConnectionAsync(string connectionId) => Task.FromResult(false);

        public Task<bool> DeleteConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<Dictionary<string, ConnectionHealthStatus>> TestAllConnectionsAsync()
            => Task.FromResult(new Dictionary<string, ConnectionHealthStatus>());

        public Task UpdateHealthStatusAsync(string connectionId, bool isHealthy, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IEnumerable<DataConnection>> GetActiveConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<DataConnection>>([connection]);

        public Task<DataConnection> UpdateConnectionAsync(DataConnection conn, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
