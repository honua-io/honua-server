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
}
