// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.Catalog;

public sealed partial class GeoservicesCatalogServiceTypingTests
{
    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetServicesDirectory_ImageServerDisabledOnTheOnlyRaster_OmitsTheImageServer(bool disabled)
    {
        var graph = BuildTypingGraph();
        graph = graph with
        {
            Publications = [.. graph.Publications.Select(layer => disabled && layer.Metadata.Id == "pub-typing-raster"
                ? layer with { DisabledProtocols = [ServiceProtocols.ImageServer] }
                : layer)],
        };
        await using var fixture = await CreateFixtureAsync(BuildRasterStoreWithRasters(), graph);

        var services = await GetServicesByNameAsync(fixture, RasterServiceName);

        services.Should().Equal(disabled ? [] : ["ImageServer"]);
    }
}
