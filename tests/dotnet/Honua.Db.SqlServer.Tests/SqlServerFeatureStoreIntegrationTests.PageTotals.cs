// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Tests;

public sealed partial class SqlServerFeatureStoreIntegrationTests
{
    private CountingConnectionFactory _reads = null!;

    private sealed class CountingConnectionFactory(ISqlServerConnectionFactory inner) : ISqlServerConnectionFactory
    {
        private int _opens;
        public int Opens => Volatile.Read(ref _opens);

        public Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _opens);
            return inner.OpenAsync(dataConnection, cancellationToken);
        }

        public Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
            => inner.OpenForEditingAsync(connection, cancellationToken);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_NonemptyLastPage_ReportsExactTotalWithOneRead()
    {
        var result = await _store.QueryAsync(LayerId, new FeatureQuery { Offset = 1, Limit = 2 });
        Assert.Equal(3, result.TotalCount);
        Assert.False(result.HasMoreResults);
        Assert.Equal(2, result.Items.Length);
        Assert.Equal(1, _reads.Opens);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_EmptyPagePastEnd_ReportsActualTotal()
    {
        var result = await _store.QueryAsync(LayerId, new FeatureQuery { Offset = 50, Limit = 2 });
        Assert.Equal(3, result.TotalCount);
        Assert.False(result.HasMoreResults);
        Assert.Empty(result.Items);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_NegativeOffset_RejectsBeforeReading()
    {
        var query = new FeatureQuery { Offset = -1 };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.QueryAsync(LayerId, query));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.QueryObjectIdsAsync(LayerId, query));
        Assert.Equal(0, _reads.Opens);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_NegativeLimit_RejectsBeforeReading()
    {
        var query = new FeatureQuery { Limit = -1 };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.QueryAsync(LayerId, query));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.QueryObjectIdsAsync(LayerId, query));
        Assert.Equal(0, _reads.Opens);
    }
}
