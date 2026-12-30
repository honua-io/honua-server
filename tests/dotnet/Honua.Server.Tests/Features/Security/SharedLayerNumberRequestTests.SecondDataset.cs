// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Security;

public sealed partial class SharedLayerNumberRequestTests
{
    // These requests read by the storage layer number, which leads to the dataset that is listed first.
    [IntegrationTheory]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [InlineData("/rest/services/test/FeatureServer/1/spatialJoin", """{"joinLayerId":55,"predicate":"intersects"}""")]
    [InlineData("/rest/services/test/FeatureServer/55/spatialJoin", """{"joinLayerId":1,"predicate":"intersects"}""")]
    [InlineData("/ogc/features/collections/second-layer/spatial-join", """{"joinLayerId":1,"predicate":"intersects"}""")]
    [InlineData("/tiles/55/0/0/0.mvt", null)]
    [InlineData("/tiles/55/tile.json", null)]
    public async Task FeatureRequest_LayerOfASecondDataset_IsAnsweredOnlyWhenTheNumberLeadsToIt(string path, string? body)
    {
        Publish(rasterFirst: false, features: Closed, raster: Open);
        var original = _fixture.GetCurrentV2GraphSnapshot().Graph;

        _fixture.MutateV2Graph(_ => SecondFeatureDataset.AddTo(original, Features, Open, listedFirst: true));
        var leadsToIt = await AnswerAsync(path, body);
        _fixture.MutateV2Graph(_ => SecondFeatureDataset.AddTo(original, Features, Open, listedFirst: false));
        var leadsToAnother = await AnswerAsync(path, body);

        leadsToIt.Should().Be(HttpStatusCode.OK);
        leadsToAnother.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    [InlineData("/tiles/55/h3/0/0/0.mvt")]
    public async Task H3Tile_LayerOfASecondDataset_IsMissingWhenTheNumberLeadsToAnother(string path)
    {
        Publish(rasterFirst: false, features: Closed, raster: Open);
        _fixture.MutateV2Graph(static graph => SecondFeatureDataset.AddTo(graph, Features, Open, listedFirst: false));

        (await AnswerAsync(path, body: null)).Should().Be(HttpStatusCode.NotFound);
    }

    // An OData write goes by the storage layer number.
    [IntegrationTheory]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [InlineData("/odata/Layers(0)/Features", 0, HttpStatusCode.Forbidden)]
    [InlineData("/odata/Layers(55)/Features", 55, HttpStatusCode.NotImplemented)]
    public async Task ODataCreate_LayerOfASecondDataset_IsRefused(string path, int layerId, HttpStatusCode expected)
    {
        Publish(rasterFirst: false, features: Closed, raster: Open);
        _fixture.MutateV2Graph(static graph => SecondFeatureDataset.AddTo(graph, Features, Open, listedFirst: false));

        var body = NewFeature.Replace("\"LayerId\":0", $"\"LayerId\":{layerId}", StringComparison.Ordinal);

        (await AnswerAsync(path, body)).Should().Be(expected);
    }
}
