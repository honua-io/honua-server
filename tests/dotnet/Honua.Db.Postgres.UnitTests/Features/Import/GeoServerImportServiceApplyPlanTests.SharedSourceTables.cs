// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Fact]
    public async Task ImportConfigurationAsync_TwoLayersOverOneSourceTable_PublishesEachFromItsOwnCopy()
    {
        var fixture = WithSecondLayerOverRoadsTable(LoadFixture("CatalogApplySlice"));
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.Copied };
        var service = CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter);

        var firstRun = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));
        var secondRun = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(firstRun).Should().Equal(
            ("layer:ops:roads", "applied", 100),
            ("layer:ops:roads_night", "applied", 101));
        publisher.Requests.Select(request => (request.LayerName, request.Schema)).Distinct().Should().Equal(
            ("roads", "honua_data"),
            ("roads_night", "honua_data"));
        publisher.Requests.Select(request => request.Table).Distinct().Should().HaveCount(2)
            .And.OnlyContain(table => table.StartsWith("roads_"));
        catalogWriter.FeatureCopyRequests.Should().OnlyContain(request => request.SourceTable == "roads");
        LayerOutcomes(secondRun).Should().Equal(
            ("layer:ops:roads", "already-applied", 100),
            ("layer:ops:roads_night", "already-applied", 101));
    }

    [Fact]
    public async Task ImportConfigurationAsync_SameLayerNameAndTableInTwoWorkspaces_CopiesIntoTwoTables()
    {
        const string soilsPath = "/geoserver/rest/workspaces/team-b/layers/soils.json";
        var fixture = LoadFixture("CatalogApplySlice");
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal);
        var teamLayer = JsonNode.Parse(responses[soilsPath])!;
        teamLayer["layer"]!["name"] = "roads";
        responses.Remove(soilsPath);
        responses["/geoserver/rest/workspaces/team-b/layers/roads.json"] = teamLayer.ToJsonString();
        responses["/geoserver/rest/workspaces/team-b/datastores/pg-b/featuretypes/roads.json"] = """{ "featureType": { "name": "roads", "attributes": { "attribute": { "name": "geom" } } } }""";
        responses["/geoserver/rest/workspaces/team-b/layers.json"] = """{"layers":{"layer":[{"name":"roads"}]}}""";
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.Copied };
        var service = CreateService(new FixtureHttpHandler(responses), new RecordingLayerPublishingService(), catalogWriter);

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture) with { WorkspaceNames = ["ops", "team-b"] });

        LayerOutcomes(result).Select(static layer => layer.Outcome).Should().Equal("applied", "applied");
        catalogWriter.FeatureCopyRequests.Should().OnlyContain(request => request.SourceTable == "roads");
        catalogWriter.FeatureCopyRequests.Select(static request => request.TargetTable).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    [Fact]
    public async Task ImportConfigurationAsync_TwoLayersOverOneTableWithoutCopies_ReportsTheUnpublishedLayerForReview()
    {
        var fixture = WithSecondLayerOverRoadsTable(LoadFixture("CatalogApplySlice"));
        var publisher = new RecordingLayerPublishingService();
        var service = CreateService(new FixtureHttpHandler(fixture.Responses), publisher, new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(
            ("layer:ops:roads", "applied", 100),
            ("layer:ops:roads_night", "manual-review", null));
        result.ApplyExecution!.StepResults.Single(step => step.SourceId == "layer:ops:roads_night")
            .Message.Should().Contain("layer:ops:roads");
        publisher.AttachRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportConfigurationAsync_SecondLayerOverAPublishedTableInALaterRun_IsReportedForReview()
    {
        var fixture = WithSecondLayerOverRoadsTable(LoadFixture("CatalogApplySlice"));
        var publisher = new RecordingLayerPublishingService();
        var service = CreateService(new FixtureHttpHandler(fixture.Responses), publisher, new RecordingMigrationCatalogWriter());

        await service.ImportConfigurationAsync(OpsApplyRequest(fixture) with { LayerNames = ["roads"] });
        var laterRun = await service.ImportConfigurationAsync(OpsApplyRequest(fixture) with { LayerNames = ["roads_night"] });

        LayerOutcomes(laterRun).Should().Equal(("layer:ops:roads_night", "manual-review", null));
        publisher.AttachRequests.Should().BeEmpty();
    }

    private static GeoServerImportRequest OpsApplyRequest(FixtureScenario fixture) => new()
    {
        GeoServerRestUrl = fixture.ServiceUrl,
        TargetHonuaUrl = "https://honua.example.test",
        DryRun = false,
        ApplyMode = true,
        AutoPublishLayers = true,
        WorkspaceNames = ["ops"],
        RequestTimeoutSeconds = 5
    };

    private static (string SourceId, string Outcome, int? LayerId)[] LayerOutcomes(GeoServerImportResult result)
        => [.. result.ApplyExecution!.StepResults
            .Where(static step => step.Kind == "layer" && step.SourceId.Contains(":roads", StringComparison.Ordinal))
            .OrderBy(static step => step.SourceId, StringComparer.Ordinal)
            .Select(static step => (step.SourceId, step.Outcome, step.HonuaLayerId))];

    private static FixtureScenario WithSecondLayerOverRoadsTable(FixtureScenario fixture)
    {
        const string layersPath = "/geoserver/rest/workspaces/ops/layers";
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal);
        var second = JsonNode.Parse(responses[$"{layersPath}/roads.json"])!;
        second["layer"]!["name"] = "roads_night";
        second["layer"]!["nativeName"] = "roads";
        responses[$"{layersPath}/roads_night.json"] = second.ToJsonString();
        responses["/geoserver/rest/workspaces/ops/datastores/pg/featuretypes/roads_night.json"] = """{ "featureType": { "name": "roads_night", "attributes": { "attribute": { "name": "geom" } } } }""";
        responses[$"{layersPath}.json"] = """{"layers":{"layer":[{"name":"roads"},{"name":"roads_night"}]}}""";
        return fixture with { Responses = responses };
    }
}
