// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

internal static class StacPublicationFixtureExtensions
{
    // Publishing a spatial table stores a feature-layer and a STAC publication under one layer index.
    internal static void AddStacPublicationsToTestService(this WebAppFixture fixture, int stacPosition)
    {
        var serviceId = fixture.GetCurrentV2GraphSnapshot().Graph.Services.Single(service =>
            service.Metadata.Name == WebAppFixture.TestServiceId &&
            service.Protocols.Contains(ServiceProtocols.Grpc, StringComparer.OrdinalIgnoreCase)).Metadata.Id;
        fixture.MutateV2Graph(graph => graph with
        {
            Publications = graph.Publications.SelectMany(publication =>
            {
                if (publication.ServiceId != serviceId || !publication.LayerIndex.HasValue)
                {
                    return new[] { publication };
                }

                var stac = publication with
                {
                    Metadata = publication.Metadata with { Id = $"stac-{publication.Metadata.Id}" },
                    PublicationType = MetadataV2LayerType.StacCollection,
                    IsPrimary = false
                };
                var pair = new List<MetadataV2Layer> { publication };
                pair.Insert(stacPosition, stac);
                return pair.ToArray();
            }).ToArray()
        });
    }
}
