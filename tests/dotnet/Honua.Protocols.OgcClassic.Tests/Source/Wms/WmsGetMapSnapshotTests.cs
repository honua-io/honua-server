// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class WmsGetMapSnapshotTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private readonly IResourceValidator _validator = Substitute.For<IResourceValidator>();

    public async Task InitializeAsync()
    {
        _fixture.ReplaceService(_validator);
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_FilteredLayerRemovedAfterValidation_RendersValidatedPublication()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var service = snapshot.Index.ServicesByName[WebAppFixture.TestServiceId];
        _validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service, snapshot));
        _fixture.MutateV2Graph(graph => graph with
        {
            Revision = graph.Revision + 1,
            Publications = graph.Publications.Where(layer => layer.ServiceId != service.Metadata.Id ||
                layer.LayerIndex != WebAppFixture.TestLayerId).ToArray(),
        });

        await AssertFilteredMapAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_ValidatorOmitsSnapshot_ResolvesCurrentPublication()
    {
        var service = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[WebAppFixture.TestServiceId];
        _validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service));

        await AssertFilteredMapAsync();
    }

    private async Task AssertFilteredMapAsync()
    {
        const string filter = """
            <Filter xmlns="http://www.opengis.net/fes/2.0">
              <PropertyIsEqualTo><ValueReference>name</ValueReference><Literal>Park</Literal></PropertyIsEqualTo>
            </Filter>
            """;
        using var response = await _fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&CRS=CRS:84&BBOX=-123,37,-122,38" +
            $"&WIDTH=64&HEIGHT=64&FORMAT=image/png&FILTER={Uri.EscapeDataString(filter)}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        await _validator.Received(1).ValidateServiceV2Async(WebAppFixture.TestServiceId, Arg.Any<CancellationToken>());
    }
}
