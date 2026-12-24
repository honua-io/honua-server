// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportTransferSemanticsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ImportLayerAsync_ReplacementReceivesFewerFeaturesThanTheSourceReports_KeepsThePriorTarget(int featuresReturned)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferShort");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"]) { FeaturesReturned = featuresReturned };

            var result = await CreateService(handler, targetSchema: schemaName).ImportLayerAsync(BuildRequest(schemaName));

            (await ReadCodesAsync(schemaName)).Should().Equal("AAA", "BBB");
            result.Success.Should().BeFalse();
            result.DataCommitted.Should().BeFalse();
            result.ErrorMessage.Should().Contain("was kept");
            result.ErrorCode.Should().Be("import.source_incomplete");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacementReceivesNothingAndNoCount_KeepsThePriorTarget()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferUncounted");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"]) { FeaturesReturned = 0, FailEveryCount = true };

            var result = await CreateService(handler, targetSchema: schemaName).ImportLayerAsync(BuildRequest(schemaName));

            (await ReadCodesAsync(schemaName)).Should().Equal("AAA", "BBB");
            result.ErrorMessage.Should().Contain("was kept");
            result.ErrorCode.Should().Be("import.source_incomplete");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ObjectIdWindowReturnsNothing_KeepsThePriorTargetAndNamesTheIncompleteRead()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferWindow");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"]) { SupportsPagination = false, FeaturesReturned = 0 };

            var result = await CreateService(handler, targetSchema: schemaName).ImportLayerAsync(BuildRequest(schemaName) with { BatchSize = 1 });

            (await ReadCodesAsync(schemaName)).Should().Equal("AAA", "BBB");
            result.ErrorCode.Should().Be("import.source_incomplete");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacingExistingTarget_HoldsTheLockAPublishOfTheTableTakes()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferPublishLock");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            bool? publishCouldStart = null;
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"])
            {
                SupportsPagination = false,
                OnObjectIdWindow = _ => publishCouldStart = PublishLockIsFree(schemaName)
            };

            var result = await CreateService(handler, targetSchema: schemaName).ImportLayerAsync(BuildRequest(schemaName) with { BatchSize = 1 });

            result.Success.Should().BeTrue(result.ErrorMessage);
            publishCouldStart.Should().BeFalse("a publish must not read rows the import is about to replace");
            PublishLockIsFree(schemaName).Should().BeTrue("the import releases the table when it commits");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private bool PublishLockIsFree(string schemaName)
    {
        using var connection = fixture.DataSource.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", $"honua.file-import.replace:{schemaName}.{TableName}");
        return (bool)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task ImportLayerAsync_SourceShrinksWhileItIsReplaced_ReplacesThePriorTarget()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferShrunk");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"]) { FeaturesReturned = 1, CountAfterDiscovery = 1 };

            var result = await CreateService(handler, targetSchema: schemaName).ImportLayerAsync(BuildRequest(schemaName));

            result.DataCommitted.Should().BeTrue(result.ErrorMessage);
            (await ReadCodesAsync(schemaName)).Should().Equal("CCC");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
