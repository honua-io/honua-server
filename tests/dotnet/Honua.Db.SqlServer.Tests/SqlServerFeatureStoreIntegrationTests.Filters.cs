// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Db.SqlServer.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Tests;

public sealed partial class SqlServerFeatureStoreIntegrationTests
{
    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_TranslatedCallerFilter_PreservesEveryConstraintOnMappedColumns()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"INSERT INTO [dbo].[{_tableName}] ([objectid], [name]) VALUES (4, 'Delta'), (5, 'Echo')");
        await Execute(connection, $"ALTER TABLE [dbo].[{_tableName}] ADD [Actual Name] nvarchar(100) NULL");
        await Execute(connection, $"UPDATE [dbo].[{_tableName}] SET [Actual Name] = [name], [name] = 'Decoy'");

        var binding = CreateBinding(_provider, "Actual Name");
        var resource = binding.Resource with
        {
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "name <> 'Alpha'" }
        };
        var reader = _provider.CreateReaderForBinding(binding with { Resource = resource });
        // Dropping any one of the four restrictions admits a different extra row.
        var query = new FeatureQuery
        {
            EnforcedSqlFilter = ExceptName("Bravo"),
            SqlFilter = ExceptName("Charlie"),
            ObjectIds = [1, 2, 3, 5]
        };
        var result = await reader.QueryAsync(LayerId, query);
        Assert.Equal(5, Assert.Single(result.Items).Id);
        Assert.Equal(5, Assert.Single(await reader.QueryObjectIdsAsync(LayerId, query)));
        Assert.Equal(1, await reader.CountAsync(LayerId, query));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_OpaqueOrSupplementalFilter_RejectsIncompleteTranslation()
    {
        var source = ExceptName("Alpha");
        var combined = SqlFragmentHelpers.CombineSqlFilters(source, new SqlFragment("other = @p0", [1]));
        await Assert.ThrowsAsync<NotSupportedException>(() => _store.CountAsync(LayerId, new FeatureQuery { SqlFilter = combined }));
        await Assert.ThrowsAsync<NotSupportedException>(() => _store.CountAsync(LayerId, new FeatureQuery
        {
            SqlFilter = source,
            SqlFilterSupplementsWhere = true
        }));
        Assert.Equal(0, _reads.Opens);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_Cql2BooleanPredicates_PreservesLiteralContext()
    {
        var resource = CreateBinding(_provider).Resource;
        var translator = new SqlServerFilterTranslator();
        Task<long> CountMatches(string expression) => _store.CountAsync(LayerId, new FeatureQuery
        {
            SqlFilter = translator.Translate(new Cql2Parser().Parse(expression), resource)
        });

        Assert.Equal(0, await CountMatches("FALSE"));
        Assert.Equal(3, await CountMatches("NOT FALSE"));
        Assert.Equal(1, await CountMatches("FALSE OR (TRUE AND name = 'Alpha')"));
        var comparison = new BinaryExpression(new Literal(true, LiteralType.Boolean),
            BinaryOperator.Equal, new Literal(false, LiteralType.Boolean));
        Assert.Equal(0, await _store.CountAsync(LayerId, new FeatureQuery
        {
            SqlFilter = translator.Translate(comparison, resource)
        }));
    }

    private static SqlFragment ExceptName(string value) => new("(attributes->>'name') <> @p0", [value])
    {
        SourceExpression = new BinaryExpression(
            new PropertyReference("name"), BinaryOperator.NotEqual, new Literal(value, LiteralType.Text))
    };
}
