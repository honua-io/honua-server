// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_WideMask_ResolvesVisibleColumnsOncePerStatement()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Limit = 1,
            OutFields = ["ID", "name"],
            EnforcedMaskedFields = ["NAME", .. Enumerable.Range(0, 512).Select(i => $"private_{i}")]
        };
        var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);
        Assert.Equal("""{"id":1}""", Assert.Single(page.Items).AttributesJson);

        // Measure just SQL construction. Adding a page must not build a second mask set.
        var build = typeof(PostgresStorageMappedFeatureReader).GetMethod(
            "BuildRawPointSelect", BindingFlags.NonPublic | BindingFlags.Instance)!;
        long Allocated(FeatureQuery request)
        {
            object?[] args = [request, true];
            build.Invoke(reader, args);
            long start = GC.GetAllocatedBytesForCurrentThread();
            build.Invoke(reader, args);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        var unpaged = Allocated(query with { Limit = null });
        Assert.InRange(Allocated(query), 1, unpaged + 8 * 1024);
        var visible = await reader.QueryGeoServicesRawPointPageAsync(1, query with { EnforcedMaskedFields = [] });
        Assert.Equal("""{"id":1,"name":"point 1"}""", Assert.Single(visible.Items).AttributesJson);
    }

    [IntegrationTest]
    public async Task CreateScopedPlannerReadBatch_LongSelect_AllocatesOneStatement()
    {
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
        var type = typeof(PostgresStorageMappedFeatureReader);
        var builderType = type.GetNestedType("SqlBuilder", BindingFlags.NonPublic)!;
        var sql = Activator.CreateInstance(builderType, true)!;
        var build = type.GetMethod("CreateScopedPlannerReadBatch", Flags)!;
        var plan = type.GetField("FirstPageTotalPlan", Flags)!.GetValue(null);
        var statement = "SELECT " + new string(' ', 16_384) + "42";
        builderType.GetMethod("Append", [typeof(string)])!.Invoke(sql, [statement]);

        await using var connection = await _source.OpenConnectionAsync();
        object?[] args = [connection, sql, plan];
        for (int i = 0; i < 8; ++i)
        {
            using var warm = (NpgsqlBatch)build.Invoke(null, args)!;
        }

        long start = GC.GetAllocatedBytesForCurrentThread();
        await using var batch = (NpgsqlBatch)build.Invoke(null, args)!;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;

        await using var reader = await batch.ExecuteReaderAsync();
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(42, reader.GetInt32(0));

        // Allow one UTF-16 copy and ample headroom for reflection and batch objects.
        Assert.InRange(bytes, 1, 3L * statement.Length);
    }
}
