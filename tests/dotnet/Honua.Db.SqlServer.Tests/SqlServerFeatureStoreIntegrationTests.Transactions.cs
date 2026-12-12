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
    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_DuplicateKeyWithXactAbortOn_RollsBackWholeBatch()
    {
        var writer = FilteredWriter(edit: new(SessionSql: "SET XACT_ABORT ON"));
        var result = await writer.ApplyEditsAsync(LayerId, DuplicateKeyBatch());

        Assert.True(result.WasRolledBack);
        Assert.Empty(result.CreatedIds);
        Assert.Equal([false, false, false], result.CreateResults.Select(r => r.IsSuccess).ToArray());
        Assert.Null(await _store.GetAsync(LayerId, 4));
        Assert.Null(await _store.GetAsync(LayerId, 5));
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_DuplicateKeyWithXactAbortOff_CommitsBothValidRows()
    {
        var writer = FilteredWriter(edit: new(SessionSql: "SET XACT_ABORT OFF"));
        var result = await writer.ApplyEditsAsync(LayerId, DuplicateKeyBatch());

        Assert.False(result.WasRolledBack);
        Assert.Equal([true, false, true], result.CreateResults.Select(r => r.IsSuccess).ToArray());
        Assert.Equal([4L, 5L], result.CreatedIds.ToArray());
        Assert.NotNull(await _store.GetAsync(LayerId, 4));
        Assert.NotNull(await _store.GetAsync(LayerId, 5));
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
    }

    private static FeatureEditBatch DuplicateKeyBatch() => FeatureEditBatch.Create(
        creates: [Row(4, "Alpha"), Row(1, "Charlie"), Row(5, "Alpha")],
        rollbackOnFailure: false);

    private sealed class EditSessionFactory(ISqlServerConnectionFactory inner, string sessionSql) : ISqlServerConnectionFactory
    {
        public Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
            => inner.OpenAsync(dataConnection, cancellationToken);

        public async Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
        {
            var sql = await inner.OpenForEditingAsync(connection, cancellationToken);
            try
            {
                await Execute(sql, sessionSql);
                return sql;
            }
            catch
            {
                await sql.DisposeAsync();
                throw;
            }
        }
    }
}
