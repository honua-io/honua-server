// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    private const string SecurityRulesPath = "/geoserver/rest/security/acl/layers.json";

    [Fact]
    public async Task ImportConfigurationAsync_SourceRulesDifferFromTheExistingLayer_ReportsTheLayerForReview()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        await ImportOpsAsync(WithSecurityRules(fixture, "{}"), publisher);

        var restricted = WithSecurityRules(fixture, """{"ops.roads.r":"ROLE_READER","ops.roads.w":"ROLE_EDITOR"}""");
        var laterRun = await ImportOpsAsync(restricted, publisher);

        AssertHeldForReview(laterRun, "access policy differs");
        publisher.AttachRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportConfigurationAsync_SameRulesAsTheExistingLayer_LinksTheLayer()
    {
        var fixture = WithSecurityRules(
            LoadFixture("CatalogApplySlice"), """{"ops.roads.r":"ROLE_READER","ops.roads.w":"ROLE_EDITOR"}""");
        var publisher = new RecordingLayerPublishingService();

        await ImportOpsAsync(fixture, publisher);
        var laterRun = await ImportOpsAsync(fixture, publisher);

        LayerOutcomes(laterRun).Should().Equal(("layer:ops:roads", "already-applied", 100));
        publisher.AttachRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task ImportConfigurationAsync_ExistingLayerWasDisabled_LeavesItDisabledAndReportsIt()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        await ImportOpsAsync(fixture, publisher);
        publisher.Access[100] = publisher.Access[100] with { Enabled = false };

        var laterRun = await ImportOpsAsync(fixture, publisher);

        AssertHeldForReview(laterRun, "it is disabled");
        publisher.AttachRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportConfigurationAsync_LayerIsPublishedByAnotherService_ReportsTheLayerForReview()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        await ImportOpsAsync(fixture, publisher);
        publisher.Access[100] = publisher.Access[100] with { IsPublishedOnlyByOtherServices = true };

        var laterRun = await ImportOpsAsync(fixture, publisher);

        AssertHeldForReview(laterRun, "already published by another service");
        publisher.AttachRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportConfigurationAsync_WithoutAutoPublishOverAnEnabledLayer_LeavesItEnabledAndReportsIt()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        await ImportOpsAsync(fixture, publisher);

        var service = CreateService(new FixtureHttpHandler(fixture.Responses), publisher, new RecordingMigrationCatalogWriter());
        var laterRun = await service.ImportConfigurationAsync(OpsApplyRequest(fixture) with { AutoPublishLayers = false });

        AssertHeldForReview(laterRun, "it is enabled");
        publisher.AttachRequests.Should().BeEmpty();
    }

    private static Task<GeoServerImportResult> ImportOpsAsync(FixtureScenario fixture, RecordingLayerPublishingService publisher)
        => CreateService(new FixtureHttpHandler(fixture.Responses), publisher, new RecordingMigrationCatalogWriter())
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

    private static FixtureScenario WithSecurityRules(FixtureScenario fixture, string rules)
        => fixture with
        {
            Responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal) { [SecurityRulesPath] = rules }
        };

    private static void AssertHeldForReview(GeoServerImportResult result, string difference)
    {
        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads")
            .Message.Should().Contain("Catalog layer 100").And.Contain(difference);
    }
}
