// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.TestKit.Postgres.Hosting;

public sealed class PostgresComponentDatabase : IAsyncDisposable
{
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;

    private readonly PostgresFixture _fixture = new(boundedResources: true);
    private string? _connectionString;

    public string ConnectionString => _connectionString
        ?? throw new InvalidOperationException("Component database has not been provisioned.");

    public async Task InitializeAsync(params string[] seedPaths)
    {
        try
        {
            await _fixture.InitializeAsync().ConfigureAwait(false);
            _connectionString = await _fixture.ProvisionDatabaseAsync(seedPaths).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var connection = _connectionString;
        _connectionString = null;
        try
        {
            if (connection is not null)
            {
                await _fixture.DropDatabaseAsync(new NpgsqlConnectionStringBuilder(connection).Database!).ConfigureAwait(false);
            }
        }
        finally
        {
            await _fixture.DisposeAsync().ConfigureAwait(false);
        }
    }
}
