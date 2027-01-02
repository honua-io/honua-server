// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Theory]
    [InlineData("EPSG:900913", 3857)]
    [InlineData("EPSG:4326", 4326)]
    public async Task ImportConfigurationAsync_LayerCoordinateSystem_IsPublishedUnderItsStandardCode(string srs, int expected)
    {
        var fixture = LoadFixture("CatalogApplySlice");
        const string layerPath = "/geoserver/rest/workspaces/ops/layers/roads.json";
        var responses = new Dictionary<string, string>(fixture.Responses, StringComparer.Ordinal);
        var layer = JsonNode.Parse(responses[layerPath])!;
        layer["layer"]!["srs"] = srs;
        responses[layerPath] = layer.ToJsonString();
        var publisher = new RecordingLayerPublishingService();

        await ImportOpsAsync(fixture with { Responses = responses }, publisher);

        publisher.Requests.Should().ContainSingle().Which.Srid.Should().Be(expected);
    }

    [Theory]
    [InlineData(102100, 3857)]
    [InlineData(900913, 3857)]
    [InlineData(3857, 3857)]
    [InlineData(4326, 4326)]
    public async Task ImportConfigurationAsync_TargetSridWebMercatorAlias_IsNormalizedToStandardCode(int targetSrid, int expected)
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();

        await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, new RecordingMigrationCatalogWriter())
            .ImportConfigurationAsync(OpsApplyRequest(fixture) with { TargetSrid = targetSrid });

        publisher.Requests.Should().ContainSingle().Which.Srid.Should().Be(expected);
    }
}
