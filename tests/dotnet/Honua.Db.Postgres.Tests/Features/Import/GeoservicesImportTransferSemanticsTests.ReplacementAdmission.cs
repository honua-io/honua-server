// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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

    [IntegrationTest]
    public async Task ImportLayerAsync_FirstImportWhoseLastObjectIdWindowIsEmpty_CreatesNoTable()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferLastWindow");
        try
        {
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"]) { SupportsPagination = false, EmptyObjectIdWindow = 2 };

            var result = await CreateService(handler, targetSchema: schemaName).ImportLayerAsync(BuildRequest(schemaName) with { BatchSize = 1 });

            result.DataCommitted.Should().BeFalse("the source listed two features and returned one");
            result.ErrorCode.Should().Be("import.source_incomplete");
            (await ReadRelationsAsync(schemaName)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_NewRowsAreCheckedForPublication_WhileReadersStillHaveTheEarlierRows()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferReaders");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            string[] readDuringTheCheck = [];
            var publisher = new Mock<ILayerPublishingService>();
            publisher.Setup(service => service.RequireImportedTableCanBePublishedAsync(
                    It.IsAny<ImportCommitScope>(), It.IsAny<LayerPublishRequest>(), It.IsAny<CancellationToken>()))
                .Callback(() => readDuringTheCheck = ReadCodes(schemaName, lockTimeout: "2s"))
                .Returns(Task.CompletedTask);
            var publication = new GeoservicesLayerPublicationService(
                NullLogger<GeoservicesLayerPublicationService>.Instance, publisher.Object);

            await CreateService(publication, new TransferFeatureServerHandler(["CCC", "DDD"]), (new FixtureConnectionProvider(fixture, null), schemaName))
                .ImportLayerAsync(BuildRequest(schemaName) with { AutoPublish = true, ServiceName = "transfer" });

            readDuringTheCheck.Should().Equal("AAA", "BBB");
            (await ReadCodesAsync(schemaName)).Should().Equal("CCC", "DDD");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_LayersOfAReplacedTableAreNotRefreshed_ReportsTheCommittedRowsAsFailed()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferNotRefreshed");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var publisher = new Mock<ILayerPublishingService>();
            publisher.Setup(service => service.RequirePublishedLayersAccessibleAsync(It.IsAny<ImportCommitScope>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            publisher.Setup(service => service.RefreshMaterializedFeaturesForSourceTableAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("refresh failed"));
            var publication = new GeoservicesLayerPublicationService(
                NullLogger<GeoservicesLayerPublicationService>.Instance, publisher.Object);

            var result = await CreateService(publication, new TransferFeatureServerHandler(["CCC", "DDD"]), (new FixtureConnectionProvider(fixture, null), schemaName))
                .ImportLayerAsync(BuildRequest(schemaName));

            result.Success.Should().BeFalse();
            result.DataCommitted.Should().BeTrue();
            result.ErrorCode.Should().Be("import.published_layer_not_refreshed");
            (await ReadCodesAsync(schemaName)).Should().Equal("CCC", "DDD");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacingExistingTarget_ReleasesPublishLockDuringRemoteDownload()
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
            publishCouldStart.Should().BeTrue("publishing must not wait for a remote download");
            PublishLockIsFree(schemaName).Should().BeTrue("the import releases the table when it commits");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacingExistingTarget_AcquiresPublishLockBeforeTableLock()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportTransferLockOrder");
        var lockTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var lockHolder = Task.Run(() => HoldPublishThenTableLockAsync(schemaName, lockTaken, releaseLock));
            var transferFinished = false;
            var handler = new TransferFeatureServerHandler(["CCC", "DDD"])
            {
                SupportsPagination = false,
                OnObjectIdWindow = objectId =>
                {
                    if (objectId == 1)
                    {
                        lockTaken.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                        return;
                    }

                    transferFinished = true;
                    releaseLock.SetResult();
                }
            };
            var result = await CreateService(handler, targetSchema: schemaName)
                .ImportLayerAsync(BuildRequest(schemaName) with { BatchSize = 1 });
            await lockHolder;
            transferFinished.Should().BeTrue("remote download must not block on the publish advisory lock");
            result.Success.Should().BeTrue(result.ErrorMessage);
            (await ReadCodesAsync(schemaName)).Should().Equal("CCC", "DDD");
            (await ReadRelationsAsync(schemaName)).Should().NotContain(relation =>
                relation.Name.StartsWith(GeoservicesImportService.StagingTablePrefix, StringComparison.Ordinal));
        }
        finally
        {
            releaseLock.TrySetResult();
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task HoldPublishThenTableLockAsync(
        string schemaName, TaskCompletionSource lockTaken, TaskCompletionSource releaseLock)
    {
        try
        {
            await using var conn = await fixture.DataSource.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", conn, tx))
            {
                lockCmd.Parameters.AddWithValue("key", $"honua.file-import.replace:{schemaName}.{TableName}");
                await lockCmd.ExecuteNonQueryAsync();
            }

            // Mirror publishers and WFS/file imports: acquire ACCESS EXCLUSIVE after the advisory lock
            // while the import is still downloading. Any table lock held before the advisory lock deadlocks (40P01).
            await using (var tableLock = new NpgsqlCommand(
                $"""LOCK TABLE "{schemaName}"."{TableName}" IN ACCESS EXCLUSIVE MODE""", conn, tx))
            {
                await tableLock.ExecuteNonQueryAsync();
            }

            lockTaken.SetResult();
            await releaseLock.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await tx.RollbackAsync();
        }
        catch (Exception ex)
        {
            lockTaken.TrySetException(ex);
            throw;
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
