// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Db.Postgres.Features.WorkflowPackages;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.WorkflowPackages;

[Collection("Database")]
public sealed class PostgresWorkflowPackageStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task ExecutionOptions_PersistAcrossStoreRestart_AndPreventStaleVersionCreation()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ExecutionOptions_PersistAcrossStoreRestart_AndPreventStaleVersionCreation));
        try
        {
            await ApplyMigrationAsync(schema);
            var connections = new TestConnectionProvider(fixture.DataSource, schema);
            var writer = new PostgresWorkflowPackageStore(connections, schema);
            var package = SamplePackage("execution");
            var originalNode = package.Graph.Nodes[0];
            var node = originalNode with
            {
                RetryPolicy = new StepRetryPolicy { MaxAttempts = 3, InitialDelaySeconds = 2 },
                FailurePolicy = WorkflowStepFailurePolicy.Skip,
                TimeoutSeconds = 10,
                Condition = new WorkflowStepCondition("source", WorkflowStepConditionKind.HasArtifact),
                ForEach = new WorkflowForEachSpec(["east", "west"])
            };
            package = await writer.SavePackageAsync(package with { Graph = package.Graph with { Nodes = [node] } });
            var hash = WorkflowPackageGraphHasher.Compute(package.Graph);
            var version = await writer.CreateVersionAsync(package.PackageId, hash, package.Graph, WorkflowPackageValidationResult.Success(hash), "author");
            var restarted = new PostgresWorkflowPackageStore(connections, schema);
            (await restarted.GetPackageAsync(package.PackageId))!.Graph.Should().BeEquivalentTo(package.Graph);
            (await restarted.GetVersionAsync(package.PackageId, version.Version))!.Graph.Should().BeEquivalentTo(package.Graph);
            await writer.SavePackageAsync(package with { Graph = package.Graph with { Nodes = [node with { TimeoutSeconds = 20 }] } });
            var staleVersion = () => restarted.CreateVersionAsync(package.PackageId, hash, package.Graph, WorkflowPackageValidationResult.Success(hash), "author");
            await staleVersion.Should().ThrowAsync<WorkflowPackageGraphConflictException>();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PackageVersionAndPublication_SurviveRestart_AndAreVisibleToAPeer()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresWorkflowPackageStoreTests));
        try
        {
            await ApplyMigrationAsync(schema);
            var writer = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var package = await writer.SavePackageAsync(SamplePackage("pkg-restart"));
            var hash = WorkflowPackageGraphHasher.Compute(package.Graph);
            var version = await writer.CreateVersionAsync(
                package.PackageId,
                hash,
                package.Graph,
                WorkflowPackageValidationResult.Success(hash),
                "author");
            var publication = await writer.SavePublicationAsync(SamplePublication(package.PackageId, version.Version, "pub-restart"));

            var peer = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            (await peer.GetPackageAsync(package.PackageId))!.Name.Should().Be("pkg-restart");
            (await peer.GetVersionAsync(package.PackageId, version.Version))!.PackageHash.Should().Be(hash);
            (await peer.GetPublicationAsync(publication.PublicationId))!.WorkflowDefinitionId.Should().Be("workflow-package:pkg-restart:v1");
            (await peer.ListPublicationsAsync(package.PackageId)).Should().ContainSingle(item => item.PublicationId == publication.PublicationId);

            var restarted = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var afterRestart = await restarted.GetPublicationAsync(publication.PublicationId);
            afterRestart.Should().NotBeNull();
            afterRestart!.Status.Should().Be(WorkflowPublicationStatus.Active);
            (await restarted.GetPackageAsync(package.PackageId))!.LatestVersion.Should().Be(1);

            var disabled = await restarted.SetPublicationStatusAsync(publication.PublicationId, WorkflowPublicationStatus.Disabled);
            disabled!.Status.Should().Be(WorkflowPublicationStatus.Disabled);
            (await peer.GetPublicationAsync(publication.PublicationId))!.Status.Should().Be(WorkflowPublicationStatus.Disabled);

            (await restarted.TryUndoSavePublicationAsync(publication with { CreatedAt = publication.CreatedAt.AddSeconds(1) }))
                .Should().BeFalse("a later publication with the same id is not the saved one");
            (await restarted.DeletePublicationAsync(publication.PublicationId))!.PublicationId.Should().Be(publication.PublicationId);
            (await peer.GetPublicationAsync(publication.PublicationId)).Should().BeNull();
            (await restarted.GetVersionAsync(package.PackageId, 1)).Should().NotBeNull();
            var resaved = await restarted.SavePublicationAsync(publication);
            (await peer.TryUndoSavePublicationAsync(resaved)).Should().BeTrue();
            (await peer.GetPublicationAsync(publication.PublicationId)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task TryCreatePackage_IdIsTaken_ReturnsNullAndKeepsTheExistingPackage()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresWorkflowPackageStoreTests) + "Create");
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var existing = SamplePackage("pkg-taken");
            (await store.TryCreatePackageAsync(existing))!.Should().BeEquivalentTo(existing);

            var refused = await store.TryCreatePackageAsync(existing with { Name = "another workflow", CreatedBy = "someone else" });

            refused.Should().BeNull();
            (await store.GetPackageAsync(existing.PackageId))!.Should().BeEquivalentTo(existing);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task CreateVersion_WhenDraftChangedAfterValidation_RejectsTheVersion()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresWorkflowPackageStoreTests) + "Conflict");
        try
        {
            await ApplyMigrationAsync(schema);
            var writer = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var package = await writer.SavePackageAsync(SamplePackage("pkg-conflict"));
            var validated = package.Graph;
            var hash = WorkflowPackageGraphHasher.Compute(validated);
            var drifted = validated with
            {
                Nodes =
                [
                    validated.Nodes[0] with
                    {
                        Parameters = new Dictionary<string, string> { ["wkb"] = "changed" }
                    }
                ]
            };
            await writer.SavePackageAsync(package with { Graph = drifted });

            var act = async () => await writer.CreateVersionAsync(
                package.PackageId,
                hash,
                validated,
                WorkflowPackageValidationResult.Success(hash),
                "author");

            await act.Should().ThrowAsync<WorkflowPackageGraphConflictException>();
            (await writer.ListVersionsAsync(package.PackageId)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task CreateVersion_StoresValidatedGraph_WhenUnhashedScheduleDrifts()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresWorkflowPackageStoreTests) + "Snapshot");
        try
        {
            await ApplyMigrationAsync(schema);
            var writer = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var package = await writer.SavePackageAsync(SamplePackage("pkg-snapshot"));
            var validated = package.Graph;
            var hash = WorkflowPackageGraphHasher.Compute(validated);
            var drifted = validated with
            {
                Schedule = new WorkflowSchedule
                {
                    CronExpression = "15 1 * * *",
                    TimeZone = "UTC",
                    Enabled = false
                }
            };
            await writer.SavePackageAsync(package with { Graph = drifted });

            var version = await writer.CreateVersionAsync(
                package.PackageId,
                hash,
                validated,
                WorkflowPackageValidationResult.Success(hash),
                "author");

            version.Graph.Schedule.Should().BeNull();
            version.Graph.Nodes.Should().ContainSingle(node => node.Parameters["wkb"] == "0101");
            (await writer.GetPackageAsync(package.PackageId))!.Graph.Schedule!.CronExpression.Should().Be("15 1 * * *");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task IncompleteDraftGraph_InPostgres_CanBeOpenedListedAndCorrected()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("wf_pkg_incomplete");
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            await store.SavePackageAsync(IncompleteSamplePackage("pkg-incomplete"));
            await InsertRawLegacyIncompletePackageAsync(schema, "pkg-legacy-omitted");

            var opened = (await store.GetPackageAsync("pkg-incomplete"))!;
            opened.Graph.Nodes.Should().ContainSingle(static node => node.NodeId == "draft-node" && node.NodeTypeId == string.Empty);
            opened.Graph.Edges.Should().ContainSingle(static edge => edge.SourceNodeId == "draft-node" && edge.TargetNodeId == string.Empty);
            opened.Graph.Schedule!.CronExpression.Should().BeEmpty();

            var legacy = (await store.GetPackageAsync("pkg-legacy-omitted"))!;
            legacy.Graph.Nodes.Should().ContainSingle(static node => node.NodeId == "n1" && node.NodeTypeId == string.Empty);
            (await store.ListPackagesAsync()).Select(static p => p.PackageId).Should().Contain(["pkg-incomplete", "pkg-legacy-omitted"]);

            var corrected = await store.TryUpdatePackageAsync(new WorkflowPackageUpdateRequest
            {
                Package = legacy with
                {
                    Graph = SamplePackage("pkg-legacy-omitted").Graph,
                    UpdatedAt = legacy.UpdatedAt.AddMinutes(1)
                },
                ExpectedUpdatedAt = legacy.UpdatedAt
            });
            corrected.Should().NotBeNull();
            corrected!.Graph.Nodes.Should().ContainSingle(static node => node.NodeTypeId == "process:geometry.area");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task SavePublication_DuplicatePublicationId_ThrowsWorkflowPublicationConflictException()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("wf_pkg_pub_dup");
        try
        {
            await ApplyMigrationAsync(schema);
            var store = new PostgresWorkflowPackageStore(new TestConnectionProvider(fixture.DataSource, schema), schema);
            var package = await store.SavePackageAsync(SamplePackage("pkg-pub-dup"));
            var hash = WorkflowPackageGraphHasher.Compute(package.Graph);
            var version = await store.CreateVersionAsync(
                package.PackageId,
                hash,
                package.Graph,
                WorkflowPackageValidationResult.Success(hash),
                "author");
            var publication = SamplePublication(package.PackageId, version.Version, "pub-dup-conflict");
            await store.SavePublicationAsync(publication);

            var duplicate = () => store.SavePublicationAsync(publication);

            var ex = await duplicate.Should().ThrowAsync<WorkflowPublicationConflictException>();
            ex.Which.PublicationId.Should().Be("pub-dup-conflict");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static WorkflowPackage IncompleteSamplePackage(string packageId)
        => SamplePackage(packageId) with
        {
            Graph = new WorkflowGraph
            {
                Nodes = [new WorkflowNode { NodeId = "draft-node", NodeTypeId = null! }],
                Edges = [new WorkflowEdge { SourceNodeId = "draft-node", TargetNodeId = null! }],
                Schedule = new WorkflowSchedule { CronExpression = null!, Enabled = false }
            }
        };

    private async Task InsertRawLegacyIncompletePackageAsync(string schema, string packageId)
    {
        await using var connection = await fixture.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = $$"""
            INSERT INTO "{{schema}}".workflow_packages (
                package_id, name, graph_json, created_at, updated_at, metadata_json)
            VALUES (
                @package_id, @name, @graph_json::jsonb, now(), now(), '{}'::jsonb)
            """;
        command.Parameters.AddWithValue("package_id", packageId);
        command.Parameters.AddWithValue("name", "Legacy incomplete draft");
        command.Parameters.AddWithValue("graph_json", """{"nodes":[{"nodeId":"n1"}],"edges":[{"sourceNodeId":"n1"}],"schedule":{"enabled":true}}""");
        await command.ExecuteNonQueryAsync();
    }

    private async Task ApplyMigrationAsync(string schema)
    {
        var sql = await File.ReadAllTextAsync(FindMigration());
        sql = sql.Replace("$HonuaSchema$", "\"" + schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"", StringComparison.Ordinal);
        await using var connection = await fixture.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string FindMigration()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        if (directory == null)
        {
            throw new DirectoryNotFoundException("Repository root could not be located.");
        }

        return Path.Join(directory.FullName, "src", "Honua.Server", "Migrations", "122_CreateWorkflowPackages.sql");
    }

    private static WorkflowPackage SamplePackage(string packageId)
        => new()
        {
            PackageId = packageId,
            Name = packageId,
            Graph = new WorkflowGraph
            {
                Nodes =
                [
                    new WorkflowNode
                    {
                        NodeId = "area",
                        NodeTypeId = "process:geometry.area",
                        Parameters = new Dictionary<string, string> { ["wkb"] = "0101" }
                    }
                ]
            },
            CreatedAt = new DateTimeOffset(2026, 9, 23, 0, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 9, 23, 0, 0, 0, TimeSpan.Zero),
            CreatedBy = "author",
            Metadata = new Dictionary<string, string> { ["source"] = "test" }
        };

    private static WorkflowPublication SamplePublication(string packageId, int version, string publicationId)
        => new()
        {
            PublicationId = publicationId,
            PackageId = packageId,
            PackageVersion = version,
            PackageHash = "hash-1",
            Target = WorkflowPublicationTarget.Schedule,
            Status = WorkflowPublicationStatus.Active,
            Schedule = new WorkflowSchedule { CronExpression = "0 0 * * *", TimeZone = "UTC", Enabled = true },
            WorkflowDefinitionId = $"workflow-package:{packageId}:v{version}",
            EndpointPath = $"/api/v1/console/workflow-publications/{publicationId}/runs",
            Eligibility = WorkflowPackageValidationResult.Success("hash-1"),
            CreatedAt = new DateTimeOffset(2026, 9, 23, 0, 1, 0, TimeSpan.Zero),
            CreatedBy = "author",
            Provenance = new Dictionary<string, string> { ["workflow.packageId"] = packageId }
        };

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource, string schemaName) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET search_path TO \"{schemaName}\", public;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
