// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Fact]
    public Task ImportConfigurationAsync_DryRunLimitedToOneWorkspace_LeavesOtherWorkspacesOutOfThePlan()
        => AssertOnlyOpsIsPlannedAsync(request => request with { DryRun = true, ApplyMode = false });

    [Fact]
    public Task ImportConfigurationAsync_ApplyLimitedToOneWorkspace_LeavesOtherWorkspacesOutOfThePlan()
        => AssertOnlyOpsIsPlannedAsync(request => request with { DryRun = false, ApplyMode = true });

    [Fact]
    public Task ImportConfigurationAsync_DryRunWithoutWorkspaceNames_PlansEveryWorkspace()
        => AssertEveryWorkspaceIsPlannedAsync(workspaceNames: null);

    [Fact]
    public Task ImportConfigurationAsync_DryRunWithEmptyWorkspaceNames_PlansEveryWorkspace()
        => AssertEveryWorkspaceIsPlannedAsync(workspaceNames: []);

    [Fact]
    public async Task ImportConfigurationAsync_LayerScopedWithoutWorkspaceOrDataStoreNames_DoesNotPersistOrCountOutOfScopeDataSources()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var request = new GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            ImportStyles = false,
            AutoPublishLayers = true,
            WorkspaceNames = null,
            DataStoreNames = null,
            LayerNames = ["ops:roads"],
            RequestTimeoutSeconds = 5
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(request);

        result.Success.Should().BeTrue();
        catalogWriter.DataSourceRequests.Select(static r => r.SourceId).Should().Equal("datastore:ops:pg");
        result.ApplyExecution!.StepResults.Should().NotContain(static step => step.SourceId == "datastore:team-b:pg-b");
        result.ReconciliationBundle!.SourceSnapshot.Counts["datastores"].Should().Be(1);
    }

    private static async Task AssertOnlyOpsIsPlannedAsync(Func<GeoServerImportRequest, GeoServerImportRequest> withMode)
    {
        var fixture = WithTeamStyle(LoadFixture("CatalogApplySlice"));

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses))
            .ImportConfigurationAsync(withMode(OpsApplyRequest(fixture) with { ImportStyles = true }));

        result.Success.Should().BeTrue();
        PlannedSourceIds(result).Should().Contain("layer:ops:roads")
            .And.NotContain(sourceId => sourceId.Contains("team-b", StringComparison.Ordinal));
        result.ImportedResources.Should().NotContain(resource => resource.WorkspaceName == "team-b" || resource.Name == "team-b");
    }

    private static async Task AssertEveryWorkspaceIsPlannedAsync(string[]? workspaceNames)
    {
        var fixture = WithTeamStyle(LoadFixture("CatalogApplySlice"));

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses)).ImportConfigurationAsync(
            OpsApplyRequest(fixture) with { DryRun = true, ApplyMode = false, ImportStyles = true, WorkspaceNames = workspaceNames });

        result.Success.Should().BeTrue();
        PlannedSourceIds(result).Should().Contain(["layer:ops:roads", "layer:team-b:soils"]);
        result.ImportedResources.Select(static resource => (resource.ResourceType, resource.Name)).Should()
            .Contain([("DataStore", "pg"), ("DataStore", "pg-b"), ("Style", "soil-fill")]);
    }

    private static string[] PlannedSourceIds(GeoServerImportResult result)
        => [.. result.ApplyPlan!.Steps.Select(static step => step.SourceId)];

    private static FixtureScenario WithTeamStyle(FixtureScenario fixture)
    {
        const string stylesPath = "/geoserver/rest/workspaces/team-b/styles";
        return fixture with
        {
            Responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal)
            {
                [$"{stylesPath}.json"] = """{"styles":{"style":[{"name":"soil-fill"}]}}""",
                [$"{stylesPath}/soil-fill.json"] = """{"style":{"name":"soil-fill","format":"css","filename":"soil-fill.css"}}""",
                [$"{stylesPath}/soil-fill.sld"] = string.Empty
            }
        };
    }
}
