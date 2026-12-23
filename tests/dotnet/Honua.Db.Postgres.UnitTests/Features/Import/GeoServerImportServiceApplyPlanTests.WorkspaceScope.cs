// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportConfigurationAsync_LimitedToOneWorkspace_LeavesOtherWorkspacesOutOfThePlan(bool dryRun)
    {
        var fixture = WithTeamStyle(LoadFixture("CatalogApplySlice"));

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses))
            .ImportConfigurationAsync(OpsApplyRequest(fixture) with { DryRun = dryRun, ApplyMode = !dryRun, ImportStyles = true });

        result.Success.Should().BeTrue();
        PlannedSourceIds(result).Should().Contain("layer:ops:roads")
            .And.NotContain(sourceId => sourceId.Contains("team-b", StringComparison.Ordinal));
        result.ImportedResources.Should().NotContain(resource => resource.WorkspaceName == "team-b" || resource.Name == "team-b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportConfigurationAsync_DryRunWithoutWorkspaces_PlansEveryWorkspace(bool sendsEmptyList)
    {
        var fixture = WithTeamStyle(LoadFixture("CatalogApplySlice"));

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses)).ImportConfigurationAsync(
            OpsApplyRequest(fixture) with { DryRun = true, ApplyMode = false, ImportStyles = true, WorkspaceNames = sendsEmptyList ? [] : null });

        result.Success.Should().BeTrue();
        PlannedSourceIds(result).Should().Contain(["workspace:ops", "layer:ops:roads", "workspace:team-b", "layer:team-b:soils"]);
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
