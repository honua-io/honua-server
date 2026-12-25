// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceDataSourceApplyTests
{
    [Fact]
    public async Task ImportConfigurationAsync_WithApplyModeAndPublicNativeTable_NamesCopyAfterNativeTable()
    {
        var fixture = WithRoadsLayerProperty(LoadFixture("CatalogApplySlice"), "nativeName", "us_roads");
        var catalogWriter = new RecordingMigrationCatalogWriter
        {
            FeatureCopyResultFactory = (_, _) => new MigrationFeatureCopyOutcome
            {
                Status = MigrationFeatureCopyStatus.Copied,
                RowCount = 1
            }
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), new RecordingLayerPublishingService(), catalogWriter)
            .ImportConfigurationAsync(ApplyRequest(fixture));

        result.Success.Should().BeTrue();
        catalogWriter.FeatureCopyRequests.Should().ContainSingle(r =>
            r.SourceSchema == "public" &&
            r.SourceTable == "us_roads" &&
            r.TargetTable.StartsWith("us_roads_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportConfigurationAsync_WithLayerNameOutsideIdentifierCharacters_StillCopiesNativeTable()
    {
        var fixture = WithRoadsLayerProperty(
            WithRoadsLayerProperty(LoadFixture("CatalogApplySlice"), "nativeName", "roads"),
            "name",
            "roads-2026");
        var catalogWriter = new RecordingMigrationCatalogWriter
        {
            FeatureCopyResultFactory = (_, _) => new MigrationFeatureCopyOutcome
            {
                Status = MigrationFeatureCopyStatus.Copied,
                RowCount = 1
            }
        };

        await CreateService(new FixtureHttpHandler(fixture.Responses), new RecordingLayerPublishingService(), catalogWriter)
            .ImportConfigurationAsync(ApplyRequest(fixture));

        catalogWriter.FeatureCopyRequests.Should().ContainSingle(r =>
            r.SourceSchema == "public" &&
            r.SourceTable == "roads" &&
            r.TargetTable.StartsWith("roads_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportConfigurationAsync_WhenCopyTargetHoldsOtherData_LeavesLayerForReviewWithoutPublishing()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter
        {
            FeatureCopyResultFactory = (_, _) => new MigrationFeatureCopyOutcome
            {
                Status = MigrationFeatureCopyStatus.TargetHoldsOtherData
            }
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(ApplyRequest(fixture));

        var layerStep = result.ApplyExecution!.StepResults.Single(s =>
            s.Kind == "layer" && s.SourceId == "layer:ops:roads");
        layerStep.Outcome.Should().Be("manual-review");
        layerStep.Message.Should().Contain("honua_data.roads");
        publisher.Requests.Should().BeEmpty();
    }

    private static GeoServerImportRequest ApplyRequest(FixtureScenario fixture) => new()
    {
        GeoServerRestUrl = fixture.ServiceUrl,
        TargetHonuaUrl = "https://honua.example.test",
        DryRun = false,
        ApplyMode = true,
        AutoPublishLayers = true,
        WorkspaceNames = ["ops"],
        RequestTimeoutSeconds = 5
    };

    private static FixtureScenario WithRoadsLayerProperty(FixtureScenario fixture, string propertyName, string value)
    {
        const string roadsLayerPath = "/geoserver/rest/workspaces/ops/layers/roads.json";
        var responses = fixture.Responses.ToDictionary(
            static kvp => kvp.Key,
            static kvp => kvp.Value,
            StringComparer.Ordinal);
        var layer = JsonNode.Parse(responses[roadsLayerPath])?.AsObject()
            ?? throw new InvalidDataException("Roads layer fixture response must be a JSON object.");
        layer["layer"]![propertyName] = value;
        if (propertyName == "name")
        {
            responses[$"/geoserver/rest/workspaces/ops/datastores/pg/featuretypes/{value}.json"] = $$"""{ "featureType": { "name": "{{value}}", "attributes": { "attribute": { "name": "geom" } } } }""";
        }

        responses[roadsLayerPath] = layer.ToJsonString();
        return fixture with { Responses = responses };
    }
}
