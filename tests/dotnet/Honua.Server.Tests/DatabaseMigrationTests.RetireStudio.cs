// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Db.Postgres.Features.Publishing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests;

public sealed partial class DatabaseMigrationTests
{
    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Migration263_PersistedStudioDeployments_RemovesRetiredRowsWhilePreservingCanonicalDeployments()
    {
        var result = BuildCanonicalUpgrader().PerformUpgrade();
        result.Successful.Should().BeTrue(result.Error?.ToString());

        await using var dataSource = Npgsql.NpgsqlDataSource.Create(_connectionString);
        var deploymentStore = new PostgresDeploymentStore(dataSource, _schemaName);
        var active = Deployment.CreateDraft(
            "canonical-survives-263",
            DeploymentSource.FromPublishedService("parcels-svc"),
            new DeploymentTarget
            {
                TargetId = "published:/services/parcels",
                Kind = DeploymentKind.FeatureService,
                HostingMode = HostingMode.ManagedService,
                RoutePrefix = "/services/parcels"
            });
        (await deploymentStore.TryCreateAsync(active)).Should().BeTrue();

        await InsertLegacyStudioDeploymentsAndRun263Async();

        var remaining = await deploymentStore.ListActiveAsync();
        remaining.Should().ContainSingle(d => d.DeploymentId == "canonical-survives-263");
    }

    private async Task InsertLegacyStudioDeploymentsAndRun263Async()
    {
        await using var connection = await OpenSchemaConnectionAsync();
        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO honua.promotion_deployments
                    (deployment_id, source_kind, source_id, target_id, status, version, document, created_at, updated_at)
                VALUES
                    ('legacy-studio-source', 'StudioPublishedVersion', 'ver-1', 'studio:/maps/a', 'Active', 0,
                     '{"deploymentId":"legacy-studio-source","source":{"kind":"studio_published_version","sourceId":"ver-1"},"target":{"targetId":"studio:/maps/a","kind":"studio_published_route","hostingMode":"managed_service"},"status":"Active"}'::jsonb,
                     NOW(), NOW()),
                    ('legacy-studio-target', 'Map', 'map-1', 'studio:/maps/b', 'Active', 0,
                     '{"deploymentId":"legacy-studio-target","source":{"kind":"map","sourceId":"map-1"},"target":{"targetId":"studio:/maps/b","kind":"studio_published_route","hostingMode":"managed_service"},"status":"Active"}'::jsonb,
                     NOW(), NOW());
                """;
            await insert.ExecuteNonQueryAsync();
        }

        const string scriptName = "Honua.Server.Migrations.263_RetireStudioTables.sql";
        await using var stream = Assembly.GetAssembly(typeof(Program))!.GetManifestResourceStream(scriptName)
            ?? throw new InvalidOperationException($"Embedded migration '{scriptName}' was not found.");
        using var reader = new StreamReader(stream);
        await using var run263 = connection.CreateCommand();
        run263.CommandText = (await reader.ReadToEndAsync()).Replace("$HonuaSchema$", _schemaName, StringComparison.Ordinal);
        await run263.ExecuteNonQueryAsync();
    }
}
