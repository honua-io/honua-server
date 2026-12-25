// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Migration.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    private const string RoadsFeatureTypePath = "/geoserver/rest/workspaces/ops/datastores/pg/featuretypes/roads.json";

    [Theory]
    [InlineData("host", "other-db.example.com")]
    [InlineData("database", "city")]
    [InlineData("port", "5433")]
    [InlineData("jndiReferenceName", "java:comp/env/jdbc/city")]
    public async Task ImportConfigurationAsync_SameTableNameInTwoDatabases_LeavesBothLayersForReview(string parameter, string otherValue)
    {
        var fixture = WithRoadsInTeamWorkspace(LoadFixture("CatalogApplySlice"), parameter, otherValue);
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.Copied };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(OpsApplyRequest(fixture) with { WorkspaceNames = ["ops", "team-b"] });

        LayerOutcomes(result).Select(static layer => layer.Outcome).Should().Equal("manual-review", "manual-review");
        result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads")
            .Message.Should().Contain("layer:ops:roads, layer:team-b:roads");
        catalogWriter.FeatureCopyRequests.Should().BeEmpty();
        publisher.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportConfigurationAsync_SameTableNameInADatabaseOutsideTheRequestedWorkspace_LeavesTheLayerForReview()
    {
        var fixture = WithRoadsInTeamWorkspace(LoadFixture("CatalogApplySlice"), "database", "city");
        var publisher = new RecordingLayerPublishingService();

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, new RecordingMigrationCatalogWriter())
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        publisher.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{ "name": "roads", "cqlFilter": "status = 'open'", "attributes": { "attribute": { "name": "geom" } } }""")]
    [InlineData("""{ "name": "roads", "metadata": { "entry": { "@key": "JDBC_VIRTUAL_TABLE", "virtualTable": { "name": "roads", "sql": "select 1" } } }, "attributes": { "attribute": { "name": "geom" } } }""")]
    [InlineData("""{ "name": "roads", "attributes": { "attribute": [{ "name": "name", "source": "strConcat(first, last)" }] } }""")]
    [InlineData("""{ "name": "roads" }""")]
    [InlineData("""{ "name": "roads", "attributes": "" }""")]
    public async Task ImportConfigurationAsync_LayerIsNotAPlainTable_LeavesTheLayerForReview(string featureType)
    {
        var fixture = WithRoadsFeatureType(LoadFixture("CatalogApplySlice"), featureType);
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.Copied };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        catalogWriter.FeatureCopyRequests.Should().BeEmpty();
        publisher.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("INCLUDE")]
    public async Task ImportConfigurationAsync_PlainTableWithAnEmptyFilterAndQuotedSources_PublishesTheLayer(string filter)
    {
        var fixture = WithRoadsFeatureType(
            LoadFixture("CatalogApplySlice"),
            $$"""{ "name": "roads", "cqlFilter": "{{filter}}", "attributes": { "attribute": [{ "name": "name", "source": "name" }, { "name": "geom", "source": "\"geom\"" }] } }""");

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), new RecordingLayerPublishingService(), new RecordingMigrationCatalogWriter())
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "applied", 100));
    }

    [Fact]
    public async Task ImportConfigurationAsync_ColumnsCannotBeCompared_LeavesTheLayerForReview()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher)
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        publisher.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportConfigurationAsync_TableNameThatHonuaCannotUse_IsHeldInThePlan()
    {
        var fixture = WithRoadsFeatureType(
            LoadFixture("CatalogApplySlice"),
            """{ "name": "roads", "nativeName": "open-roads", "attributes": { "attribute": { "name": "geom" } } }""");

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses))
            .ImportConfigurationAsync(OpsApplyRequest(fixture) with { DryRun = true });

        result.ApplyPlan!.ManualReviewItems.Should().Contain(static item =>
            item.SourceId == "layer:ops:roads" && item.Reason.Contains("table name"));
    }

    [Fact]
    public async Task ImportConfigurationAsync_LayerIsAlreadyPublished_SaysThatItsRowsWereNotRefreshed()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.AlreadyApplied };
        var service = CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter);

        await service.ImportConfigurationAsync(OpsApplyRequest(fixture));
        var repeated = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        var step = repeated.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads");
        step.Outcome.Should().Be("already-applied");
        step.Message.Should().Contain("did not refresh them").And.Contain("matched by name");
    }

    [Fact]
    public async Task ImportConfigurationAsync_DryRunOfALayerThatIsNotAPlainTable_SaysThatItNeedsReview()
    {
        var fixture = WithRoadsFeatureType(LoadFixture("CatalogApplySlice"), """{ "name": "roads", "cqlFilter": "status = 'open'", "attributes": { "attribute": { "name": "geom" } } }""");

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses))
            .ImportConfigurationAsync(OpsApplyRequest(fixture) with { DryRun = true });

        result.ResourcesManualReview.Should().BePositive();
        result.ImportedResources.Single(static resource => resource.ResourceType == "Layer")
            .Notes.Should().StartWith("Would need manual review.").And.Contain("match a filter");
        result.ApplyPlan!.ManualReviewItems.Should().Contain(static item => item.SourceId == "layer:ops:roads");
    }

    [Fact]
    public async Task ImportConfigurationAsync_FeatureTypeCannotBeRead_LeavesTheLayerForReview()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal);
        responses.Remove(RoadsFeatureTypePath);
        var publisher = new RecordingLayerPublishingService();

        var result = await CreateService(new FixtureHttpHandler(responses), publisher, new RecordingMigrationCatalogWriter())
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        publisher.Requests.Should().BeEmpty();
    }

    private static FixtureScenario WithRoadsFeatureType(FixtureScenario fixture, string featureType)
        => fixture with
        {
            Responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal)
            {
                [RoadsFeatureTypePath] = $$"""{ "featureType": {{featureType}} }"""
            }
        };

    private static FixtureScenario WithRoadsInTeamWorkspace(FixtureScenario fixture, string parameter, string value)
    {
        const string workspacePath = "/geoserver/rest/workspaces/team-b";
        const string storePath = $"{workspacePath}/datastores/pg-b.json";
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal);
        var layer = JsonNode.Parse(responses[$"{workspacePath}/layers/soils.json"])!;
        layer["layer"]!["name"] = "roads";
        responses[$"{workspacePath}/layers/roads.json"] = layer.ToJsonString();
        responses[$"{workspacePath}/layers.json"] = """{"layers":{"layer":[{"name":"roads"}]}}""";
        responses[$"{workspacePath}/datastores/pg-b/featuretypes/roads.json"] = """{ "featureType": { "name": "roads", "attributes": { "attribute": { "name": "geom" } } } }""";

        var store = JsonNode.Parse(responses[storePath])!;
        var entries = store["dataStore"]!["connectionParameters"]!["entry"]!.AsArray();
        foreach (var entry in entries.Where(entry => (string?)entry!["@key"] == parameter).ToArray())
        {
            entries.Remove(entry);
        }

        entries.Add(new JsonObject { ["@key"] = parameter, ["$"] = value });
        responses[storePath] = store.ToJsonString();
        return fixture with { Responses = responses };
    }
}
