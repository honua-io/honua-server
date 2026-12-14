// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed class PostgresMigrationBatchRunCatalogTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task CreateAsync_PersistsBatchAndChildren_AndIsIdempotent()
    {
        var catalog = CreateCatalog();
        var batchId = $"batch-{Guid.NewGuid():N}"[..16];

        var record = NewBatch(batchId, 2);
        var children = NewChildren(batchId);

        var created = await catalog.CreateAsync(record, manifestBody: "{\"artifactKind\":\"honua.migration.manifest\"}", children);
        created.BatchId.Should().Be(batchId);
        created.TotalChildren.Should().Be(2);

        // Idempotent: re-create with different children is a no-op.
        await catalog.CreateAsync(record with { SourceDisplayName = "ignored" }, manifestBody: null, []);

        var persistedChildren = await catalog.GetChildrenAsync(batchId);
        persistedChildren.Should().HaveCount(2);
        persistedChildren[0].SourceResourceId.Should().Be("resource:x:layer:0");
        persistedChildren[1].DependsOn.Should().ContainSingle().Which.Should().Be("resource:x:layer:0");

        var manifest = await catalog.GetManifestBodyAsync(batchId);
        manifest.Should().Contain("honua.migration.manifest");
    }

    [IntegrationTest]
    public async Task CreateAsync_PublicationTarget_SurvivesCatalogRestartAndStatusUpdates()
    {
        var catalog = CreateCatalog();
        var batchId = $"batch-{Guid.NewGuid():N}"[..16];
        var target = new GeoservicesImportTarget
        {
            ServiceName = "logical-parcels",
            ServiceId = "planned-service",
            PublicName = "Parcels",
            FolderId = "planned-folder",
            FolderName = "Survey",
            Namespace = "published",
            TenantId = "resolved-owner"
        };
        var child = NewChildren(batchId)[0] with { ServiceName = target.ServiceName, Target = target };
        await catalog.CreateAsync(NewBatch(batchId, 1), null, [child]);

        var restarted = CreateCatalog();
        (await restarted.GetChildrenAsync(batchId)).Should().ContainSingle().Which.Target.Should().BeEquivalentTo(target);
        var running = await restarted.UpdateChildAsync(batchId, 0, MigrationBatchChildStatus.Running,
            "job-1", null, null, DateTimeOffset.UtcNow);
        running!.Target.Should().BeEquivalentTo(target);
        await restarted.CreateAsync(NewBatch(batchId, 1), null, [child with { Target = target with { FolderId = null } }]);
        (await restarted.GetChildrenAsync(batchId)).Single().Target.Should().BeEquivalentTo(target);
    }

    [IntegrationTest]
    public async Task UpdateChildAsync_AdvancesStatus_AndIsStickyTerminal()
    {
        var catalog = CreateCatalog();
        var batchId = $"batch-{Guid.NewGuid():N}"[..16];
        await catalog.CreateAsync(NewBatch(batchId, 2), null, NewChildren(batchId));

        var running = await catalog.UpdateChildAsync(
            batchId, 0, MigrationBatchChildStatus.Running, "job-1", null, null, DateTimeOffset.UtcNow);
        running!.Status.Should().Be(MigrationBatchChildStatus.Running);
        running.JobId.Should().Be("job-1");

        var succeeded = await catalog.UpdateChildAsync(
            batchId, 0, MigrationBatchChildStatus.Succeeded, "job-1", 99, null, DateTimeOffset.UtcNow);
        succeeded!.Status.Should().Be(MigrationBatchChildStatus.Succeeded);
        succeeded.PublishedLayerId.Should().Be(99);

        // Terminal state is sticky: a late update is refused.
        var refused = await catalog.UpdateChildAsync(
            batchId, 0, MigrationBatchChildStatus.Failed, "job-1", null, "late", DateTimeOffset.UtcNow);
        refused!.Status.Should().Be(MigrationBatchChildStatus.Succeeded);
    }

    [IntegrationTest]
    public async Task UpdateBatchAsync_RollsUpCounts_AndIsStickyTerminal()
    {
        var catalog = CreateCatalog();
        var batchId = $"batch-{Guid.NewGuid():N}"[..16];
        await catalog.CreateAsync(NewBatch(batchId, 2), null, NewChildren(batchId));

        (await catalog.GetActiveBatchIdsAsync()).Should().Contain(batchId);

        var succeeded = await catalog.UpdateBatchAsync(
            batchId, MigrationBatchRunStatus.Succeeded, 2, 0, 0, DateTimeOffset.UtcNow, true, "done");
        succeeded!.Status.Should().Be(MigrationBatchRunStatus.Succeeded);
        succeeded.SucceededChildren.Should().Be(2);
        succeeded.RelationshipsApplied.Should().BeTrue();

        // Terminal batch state is sticky.
        var refused = await catalog.UpdateBatchAsync(
            batchId, MigrationBatchRunStatus.Failed, 0, 2, 0, DateTimeOffset.UtcNow, null, null);
        refused!.Status.Should().Be(MigrationBatchRunStatus.Succeeded);

        (await catalog.GetActiveBatchIdsAsync()).Should().NotContain(batchId);
    }

    [IntegrationTest]
    public async Task UpdateBatchAsync_PersistsFidelityVerdictAndDifferences_AtTheTerminalTransition()
    {
        var catalog = CreateCatalog();
        var batchId = $"batch-{Guid.NewGuid():N}"[..16];
        await catalog.CreateAsync(NewBatch(batchId, 2), null, NewChildren(batchId));

        (await catalog.GetAsync(batchId))!.FidelityVerdict.Should().BeNull("no verdict exists while the batch is running");

        var child = await catalog.UpdateChildAsync(
            batchId, 0, MigrationBatchChildStatus.Succeeded, "job-1", 99, null, DateTimeOffset.UtcNow,
            MigrationFidelityVerdicts.Unverified);
        child!.FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Unverified);

        var difference = new MigrationFidelityDifference
        {
            Code = MigrationFidelityDifferenceCodes.RelationshipOmitted,
            Severity = MigrationFidelityDifferenceSeverities.Blocking,
            Subject = "resource:x:layer:0:relationship:7",
            Expected = "relationship persisted onto the target",
            Actual = "relationship deferred",
            Summary = "Relationship 'resource:x:layer:0:relationship:7' was discovered on the source but not persisted."
        };
        await catalog.UpdateBatchAsync(
            batchId, MigrationBatchRunStatus.NeedsReview, 2, 0, 0, DateTimeOffset.UtcNow, true, "review",
            MigrationFidelityVerdicts.Incomplete, [difference]);

        var persisted = await catalog.GetAsync(batchId);
        persisted!.FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Incomplete);
        persisted.FidelityDifferences.Should().ContainSingle().Which.Should().BeEquivalentTo(difference);
        (await catalog.GetChildrenAsync(batchId))[0].FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Unverified);

        // Terminal state stays sticky for the verdict as well.
        await catalog.UpdateBatchAsync(
            batchId, MigrationBatchRunStatus.Succeeded, 2, 0, 0, DateTimeOffset.UtcNow, null, null,
            MigrationFidelityVerdicts.FullFidelity, []);
        (await catalog.GetAsync(batchId))!.FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Incomplete);
    }

    [IntegrationTest]
    public async Task GetActiveBatchIdsAsync_WhenConfiguredPoolIsFull_WaitsForCapacity()
    {
        var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 1,
            ApplicationName = $"catalog-pool-{Guid.NewGuid():N}"
        };
        await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
        var catalog = new PostgresMigrationBatchRunCatalog(dataSource,
            NullLogger<PostgresMigrationBatchRunCatalog>.Instance);
        await using (var heldConnection = await dataSource.OpenConnectionAsync())
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            Func<Task> read = async () => await catalog.GetActiveBatchIdsAsync(cancellation.Token);
            await read.Should().ThrowAsync<OperationCanceledException>();
        }
        using var available = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await catalog.GetActiveBatchIdsAsync(available.Token);
    }

    private PostgresMigrationBatchRunCatalog CreateCatalog()
        => new(fixture.DataSource, NullLogger<PostgresMigrationBatchRunCatalog>.Instance);

    private static MigrationBatchRunRecord NewBatch(string batchId, int total) => new()
    {
        BatchId = batchId,
        SourceKind = "geoservices-rest",
        SourceUrl = "https://example.com/FeatureServer",
        Status = MigrationBatchRunStatus.Running,
        StartedAt = DateTimeOffset.UtcNow,
        TotalChildren = total,
        ApplyRelationships = true
    };

    private static MigrationBatchChildRecord[] NewChildren(string batchId) =>
    [
        new MigrationBatchChildRecord
        {
            BatchId = batchId,
            Ordinal = 0,
            SourceResourceId = "resource:x:layer:0",
            ServiceUrl = "https://example.com/FeatureServer",
            SourceLayerId = 0,
            TableName = "origin",
            Status = MigrationBatchChildStatus.Pending,
            UpdatedAt = DateTimeOffset.UtcNow
        },
        new MigrationBatchChildRecord
        {
            BatchId = batchId,
            Ordinal = 1,
            SourceResourceId = "resource:x:layer:1",
            ServiceUrl = "https://example.com/FeatureServer",
            SourceLayerId = 1,
            TableName = "related",
            DependsOn = ["resource:x:layer:0"],
            Status = MigrationBatchChildStatus.Pending,
            UpdatedAt = DateTimeOffset.UtcNow
        }
    ];

}
