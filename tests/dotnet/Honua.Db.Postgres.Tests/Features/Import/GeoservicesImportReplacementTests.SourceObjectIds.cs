// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportReplacementTests
{
    [Fact]
    public async Task ImportLayerAsync_SourceObjectIds_KeepsThemAndContinuesTheSequencePastTheHighest()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportSourceObjectIds");
        try
        {
            using var handler = new ReplacementFeatureServerHandler(["AAA", "BBB", "CCC"]) { SourceObjectIds = [10, 11, 57] };
            var service = CreateService(handler, targetSchema: schemaName);

            var result = await service.ImportLayerAsync(BuildRequest(schemaName, overwrite: false));

            result.Success.Should().BeTrue(result.ErrorMessage);
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var read = new NpgsqlCommand(
                $"""SELECT string_agg(objectid::text || ':' || code, ',' ORDER BY objectid) FROM "{schemaName}"."{TableName}" """,
                connection);
            (await read.ExecuteScalarAsync()).Should().Be("10:AAA,11:BBB,57:CCC");
            await using var insert = new NpgsqlCommand(
                $"""INSERT INTO "{schemaName}"."{TableName}" (code) VALUES ('DDD') RETURNING objectid""",
                connection);
            (await insert.ExecuteScalarAsync()).Should().Be(58L);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public Task ImportLayerAsync_PagedOutputFieldsWithoutObjectId_KeepsSourceObjectIds()
        => AssertOutputFieldsWithoutObjectIdKeepSourceObjectIdsAsync(SourcePagination.Supported);

    [Fact]
    public Task ImportLayerAsync_UnpagedOutputFieldsWithoutObjectId_KeepsSourceObjectIds()
        => AssertOutputFieldsWithoutObjectIdKeepSourceObjectIdsAsync(SourcePagination.Unsupported);

    private async Task AssertOutputFieldsWithoutObjectIdKeepSourceObjectIdsAsync(SourcePagination pagination)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportOutputFieldsObjectIds");
        try
        {
            using var handler = new ReplacementFeatureServerHandler(["AAA", "BBB", "CCC"])
            {
                SourceObjectIds = [10, 11, 57],
                SupportsPagination = pagination == SourcePagination.Supported
            };
            var service = CreateService(handler, targetSchema: schemaName);

            var result = await service.ImportLayerAsync(
                BuildRequest(schemaName, overwrite: false) with { OutputFields = ["code"], BatchSize = 1 });

            result.Success.Should().BeTrue(result.ErrorMessage);
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var read = new NpgsqlCommand(
                $"""SELECT string_agg(objectid::text || ':' || code, ',' ORDER BY objectid) FROM "{schemaName}"."{TableName}" """,
                connection);
            (await read.ExecuteScalarAsync()).Should().Be("10:AAA,11:BBB,57:CCC");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private enum SourcePagination
    {
        Supported,
        Unsupported
    }
}
