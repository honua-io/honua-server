// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Fact]
    public async Task ImportConfigurationAsync_DryRunOfOneWorkspace_CountsOnlyItsIncompatibleResources()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        const string storePath = "/geoserver/rest/workspaces/team-b/datastores/pg-b.json";
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal);
        var store = JsonNode.Parse(responses[storePath])!;
        store["dataStore"]!["type"] = "Unknown store";
        responses[storePath] = store.ToJsonString();
        var service = CreateService(
            new FixtureHttpHandler(responses), new RecordingLayerPublishingService(), new RecordingMigrationCatalogWriter());
        var dryRun = OpsApplyRequest(fixture) with { DryRun = true, ApplyMode = false };

        var ops = await service.ImportConfigurationAsync(dryRun);
        var teamB = await service.ImportConfigurationAsync(dryRun with { WorkspaceNames = ["team-b"] });

        ops.Warnings.Should().NotContain(warning => warning.Contains("incompatible", StringComparison.Ordinal));
        teamB.Warnings.Should().ContainSingle(warning => warning.StartsWith("1 resources are incompatible", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportConfigurationAsync_DryRunWithRasterAndNonPostGisLayers_ReportsManualReviewInsteadOfWouldBeCreated()
    {
        var fixture = WithRasterElevationLayer(LoadFixture("MixedCatalog"));
        var service = CreateService(
            new FixtureHttpHandler(fixture.Responses),
            new RecordingLayerPublishingService(),
            new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(new Honua.Core.Features.Migration.Domain.GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = true,
            ApplyMode = false,
            ImportStyles = false,
            WorkspaceNames = ["demo"],
            RequestTimeoutSeconds = 5
        });

        result.Success.Should().BeTrue();
        var layerNotes = result.ImportedResources
            .Where(static resource => resource.ResourceType == "Layer")
            .ToDictionary(static resource => resource.Name, static resource => resource.Notes, StringComparer.Ordinal);
        layerNotes["elevation"].Should().NotBe("Would be created").And.Contain("manual review");
        layerNotes["closed"].Should().NotBe("Would be created");
        layerNotes["roads"].Should().Be("Would be created");
    }

    private static FixtureScenario WithRasterElevationLayer(FixtureScenario fixture)
    {
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal)
        {
            ["/geoserver/rest/workspaces/demo/layers.json"] = """{"layers":{"layer":[{"name":"closed"},{"name":"elevation"},{"name":"roads"}]}}""",
            ["/geoserver/rest/workspaces/demo/layers/elevation.json"] = """
                {
                  "layer": {
                    "name": "elevation",
                    "title": "Elevation DEM",
                    "type": "RASTER",
                    "enabled": true,
                    "queryable": true,
                    "resource": {
                      "href": "https://example.com/geoserver/rest/workspaces/demo/coveragestores/imagery/coverages/elevation.json"
                    }
                  }
                }
                """,
            ["/geoserver/rest/workspaces/demo/coveragestores/imagery/coverages/elevation.json"] = """{"coverage":{"name":"elevation"}}"""
        };
        return fixture with { Responses = responses };
    }
}
