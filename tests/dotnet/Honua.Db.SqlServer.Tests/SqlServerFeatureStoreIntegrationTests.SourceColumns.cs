// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Tests;

public sealed partial class SqlServerFeatureStoreIntegrationTests
{
    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_MappedAttribute_ReadsFiltersSortsAndEditsThePhysicalColumn()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"ALTER TABLE [dbo].[{_tableName}] ADD [Actual Name] nvarchar(100) NULL");
        await Execute(connection, $"""
            UPDATE [dbo].[{_tableName}]
            SET [Actual Name] = CASE [objectid] WHEN 1 THEN N'Zebra' WHEN 2 THEN N'Yak' ELSE N'Alpha' END
            """);

        var reader = _provider.CreateReaderForBinding(CreateBinding(_provider, "Actual Name"));
        var result = await reader.QueryAsync(LayerId, new FeatureQuery { OrderBy = [OrderByClause.Asc("name")], Limit = 2 });
        Assert.Equal(new long[] { 3, 2 }, result.Items.Select(f => f.Id));
        Assert.Equal("Alpha", result.Items[0].Attributes["name"]);
        Assert.Equal(1L, await reader.CountAsync(LayerId, new FeatureQuery { Where = "name = 'Zebra'" }));

        var original = await reader.GetAsync(LayerId, 1);
        Assert.True(original.HasValue);
        var condition = new FeatureEditPrecondition
        {
            ObjectId = 1,
            ExpectedStateToken = FeatureStateToken.FromReadSnapshot(original.Value)
        };
        var edited = await FilteredWriter("name IN ('Zebra','Zulu')", new(NameColumn: "Actual Name")).ApplyEditsAsync(
            LayerId, FeatureEditBatch.Create(updates: [Row(1, "Zulu")], preconditions: [condition]));
        Assert.True(edited.IsSuccess);
        Assert.Equal("Zulu", (await reader.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task GetAsync_MappedKeyAndGeometry_UsesTheDeclaredSourceColumns()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"ALTER TABLE [dbo].[{_tableName}] ADD [Actual Id] bigint NULL, [Point]] Value] geometry NULL");
        await Execute(connection, $"""
            UPDATE [dbo].[{_tableName}]
            SET [Actual Id] = [objectid] + 10, [Point]] Value] = [shape], [shape] = NULL
            """);
        var binding = CreateBinding(_provider);
        var resource = binding.Resource with
        {
            SchemaFields = binding.Resource.SchemaFields.Select(field => field.Name switch
            {
                "objectid" => field with { SourceColumn = "Actual Id" },
                "shape" => field with { SourceColumn = "Point] Value" },
                _ => field
            }).ToArray()
        };
        var reader = _provider.CreateReaderForBinding(binding with { Resource = resource });

        var value = await reader.GetAsync(LayerId, 12);

        Assert.True(value.HasValue);
        Assert.NotNull(value.Value.Geometry);
        Assert.Equal("Bravo", value.Value.Attributes["name"]);
        Assert.False(value.Value.Attributes.ContainsKey("objectid"));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_SourceColumnMatchesAnotherAlias_OrdersByRequestedField()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"ALTER TABLE [dbo].[{_tableName}] ADD [label] nvarchar(100) NULL");
        await Execute(connection, $"""
            UPDATE [dbo].[{_tableName}]
            SET [label] = CASE [objectid] WHEN 1 THEN N'Zebra' WHEN 2 THEN N'Yak' ELSE N'Alpha' END
            """);
        var binding = CreateBinding(_provider, "label");
        var resource = binding.Resource with
        {
            SchemaFields = [.. binding.Resource.SchemaFields,
                new MetadataV2Field { Name = "label", SourceColumn = "name", Type = MetadataV2FieldType.String }]
        };
        var reader = _provider.CreateReaderForBinding(binding with { Resource = resource });

        var page = await reader.QueryAsync(LayerId, new FeatureQuery { OrderBy = [OrderByClause.Asc("name")], Limit = 2 });

        Assert.Equal(new long[] { 3, 2 }, page.Items.Select(f => f.Id));
        Assert.Equal("Alpha", page.Items[0].Attributes["name"]);
        Assert.Equal("Charlie", page.Items[0].Attributes["label"]);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_DuplicatePhysicalAttribute_RejectsBindingBeforeOpeningConnection()
    {
        var binding = CreateBinding(_provider);
        var resource = binding.Resource with
        {
            SchemaFields = [.. binding.Resource.SchemaFields,
                new MetadataV2Field { Name = "label", SourceColumn = "NAME", Type = MetadataV2FieldType.String }]
        };
        var reader = _provider.CreateReaderForBinding(binding with { Resource = resource });

        await Assert.ThrowsAsync<ArgumentException>(() => reader.QueryAsync(LayerId,
            new FeatureQuery { OrderBy = [OrderByClause.Asc("name"), OrderByClause.Asc("label")] }));
        Assert.Equal(0, _reads.Opens);
    }
}
