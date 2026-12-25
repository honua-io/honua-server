// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ExportEndpointTests
{
    private const int SiblingLayerIndex = 77;

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task CreateExport_ExportIdOfAnotherLayerOfTheSameDataset_IsRefused()
    {
        var first = await PublishAsync(IdentityField);
        PublishDatasetAsSecondLayer();

        using var response = await _client.PostAsJsonAsync(ExportsRoute, new
        {
            source = new { kind = "layer", serviceId = WebAppFixture.TestServiceId, layerId = SiblingLayerIndex },
            exportId = _exportId,
            identityField = IdentityField,
            minZoom = 0,
            maxZoom = 0
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("already exports a different layer");
        (await ReadJsonAsync<ExportPointer>(first.PointerKey)).Version.Should().Be(first.Version);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_LayerPublishedAgainUnderANewPublication_KeepsTheExportId()
    {
        var first = await PublishAsync(IdentityField);
        _fixture.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(layer => IsTestLayer(layer.ServiceId, layer.LayerIndex)
                ? layer with { Metadata = layer.Metadata with { Id = $"{layer.Metadata.Id}-again" } }
                : layer)]
        });

        var second = await PublishAsync(IdentityField);

        second.Version.Should().NotBe(first.Version);
    }

    private void PublishDatasetAsSecondLayer()
        => _fixture.MutateV2Graph(graph =>
        {
            var first = graph.Publications.Single(layer => IsTestLayer(layer.ServiceId, layer.LayerIndex));
            var second = first with
            {
                Metadata = first.Metadata with { Id = $"{first.Metadata.Id}-sibling", Name = "sibling" },
                LayerIndex = SiblingLayerIndex
            };
            return graph with { Publications = [.. graph.Publications, second] };
        });

    private bool IsTestLayer(string serviceId, int? layerIndex)
        => layerIndex == WebAppFixture.TestLayerId
            && _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[WebAppFixture.TestServiceId].Metadata.Id == serviceId;
}
