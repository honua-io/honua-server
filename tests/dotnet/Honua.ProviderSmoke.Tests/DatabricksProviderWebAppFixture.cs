// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace Honua.ProviderSmoke.Tests;

public sealed class DatabricksProviderWebAppFixture : IAsyncLifetime
{
    private const string WorkspaceHost = "https://databricks-smoke.example.test";
    private const string WarehouseId = "smoke-warehouse";
    private const string Token = "smoke-token";

    private string _dbPath = null!;
    private WebApplicationFactory<Program> _factory = null!;

    public HttpClient Client { get; private set; } = null!;

    internal StubDatabricksHttpMessageHandler StubHandler { get; } = new(ProviderSmokeData.Parcels);

    public Task InitializeAsync()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"honua_databricks_smoke_{Guid.NewGuid():N}.duckdb");
        var connection = CreateConnection();
        var graph = ProviderSmokeGraph.Build(
            locator: "main.gis.parcels",
            connectionId: connection.ConnectionId.ToString(),
            connectionProvider: "databricks");

        _factory = ConfiguredWebApplicationFactory.Create(builder => ConfigureHost(builder, graph, connection));
        Client = _factory.CreateClient();
        Client.Timeout = TimeSpan.FromMinutes(2);
        return Task.CompletedTask;
    }

    private static DataConnection CreateConnection()
        => new()
        {
            ConnectionId = Guid.NewGuid(),
            Name = "databricks-smoke-connection",
            Provider = "databricks",
            Host = "databricks-smoke.example.test",
            Port = 443,
            DatabaseName = "main",
            Username = "token",
            ConnectionString = $"Host={WorkspaceHost};WarehouseId={WarehouseId};Token={Token}",
            IsActive = true,
            SslRequired = true,
            SslMode = SslMode.VerifyFull,
        };

    private void ConfigureHost(
        IWebHostBuilder builder,
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph graph,
        DataConnection connection)
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("HONUA_DEV_AUTH", "true");
        builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "true");
        builder.UseSetting("HONUA_SKIP_MIGRATIONS", "true");

        ProviderSmokeHostConfiguration.ApplySettings(builder, BuildProviderSettings());
        builder.ConfigureTestServices(services => RegisterTestServices(services, graph, connection));
    }

    private Dictionary<string, string?> BuildProviderSettings()
        => new()
        {
            ["DataSource:Provider"] = "duckdb",
            ["DuckDB:DatabasePath"] = _dbPath,
            ["DuckDB:ReadOnly"] = "false",
            ["Experimental:Features:DatabricksProvider"] = "true",
            ["Databricks:Enabled"] = "true",
            ["Databricks:Host"] = WorkspaceHost,
            ["Databricks:WarehouseId"] = WarehouseId,
            ["Databricks:Token"] = Token,
            ["Databricks:Catalog"] = "main",
            ["Databricks:Schema"] = "gis",
            ["Databricks:PollIntervalMilliseconds"] = "1",
            ["Databricks:MaxRetryAttempts"] = "0",
        };

    private void RegisterTestServices(
        IServiceCollection services,
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph graph,
        DataConnection connection)
    {
        services.RemoveAll<IMetadataV2GraphProvider>();
        services.RemoveAll<IMetadataV2GraphStore>();
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        services.AddSingleton(graphProvider);
        services.AddSingleton<IMetadataV2GraphProvider>(sp => sp.GetRequiredService<TestMetadataV2GraphProvider>());
        services.AddSingleton<IMetadataV2GraphStore>(sp => sp.GetRequiredService<TestMetadataV2GraphProvider>());

        services.RemoveAll<ISecureConnectionRegistry>();
        services.AddSingleton<ISecureConnectionRegistry>(new SingleConnectionRegistry(connection));
        services.RemoveAll<ISecureConnectionResolver>();
        services.AddSingleton<ISecureConnectionResolver>(new SingleConnectionResolver(connection));

        services.PostConfigure<HttpClientFactoryOptions>(DatabricksServiceClientName.Default, options =>
        {
            options.HttpMessageHandlerBuilderActions.Clear();
            options.HttpMessageHandlerBuilderActions.Add(httpBuilder => httpBuilder.PrimaryHandler = StubHandler);
        });
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync().ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(_dbPath) && File.Exists(_dbPath))
        {
            try
            {
                File.Delete(_dbPath);
            }
            catch (IOException)
            {
                // Best-effort cleanup for temp DuckDB primary file.
            }
        }
    }

    private sealed class SingleConnectionRegistry(DataConnection connection) : ISecureConnectionRegistry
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
            => Task.FromResult<DataConnection?>(string.Equals(connection.Name, connectionName, StringComparison.OrdinalIgnoreCase) ? connection : null);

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

    private sealed class SingleConnectionResolver(DataConnection connection) : ISecureConnectionResolver
    {
        public Task<string> ResolveConnectionStringAsync(string connectionName, CancellationToken cancellationToken = default)
            => string.Equals(connection.Name, connectionName, StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(connection.ConnectionString!)
                : throw new InvalidOperationException($"Unknown connection '{connectionName}'.");

        public Task<string> ResolveConnectionStringAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => connection.ConnectionId == connectionId
                ? Task.FromResult(connection.ConnectionString!)
                : throw new InvalidOperationException($"Unknown connection id '{connectionId}'.");

        public Task<bool> TestConnectionHealthAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Equals(connection.Name, connectionName, StringComparison.OrdinalIgnoreCase));

        public Task<IReadOnlyList<string>> GetAvailableConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([connection.Name]);
    }
}
