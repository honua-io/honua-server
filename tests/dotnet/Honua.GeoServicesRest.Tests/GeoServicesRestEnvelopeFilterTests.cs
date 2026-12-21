// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;

namespace Honua.Db.GeoServicesRest.Tests;

public sealed class GeoServicesRestEnvelopeFilterTests
{
    private const string ServiceUrl = "https://example.com/rest/services/parcels/FeatureServer";

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_EnvelopeMissingACoordinate_IsRejectedRatherThanDropped()
    {
        var spatial = SpatialFilter.Create(
            geometry: [],
            spatialRelationship: SpatialRelationship.EnvelopeIntersects,
            srid: 4326,
            isSimpleEnvelope: true,
            allowEnvelopeOnly: true,
            envelopeMinX: -10,
            envelopeMinY: -20,
            envelopeMaxX: 30,
            envelopeMaxY: null);
        var query = new FeatureQuery { SpatialFilter = spatial };

        Assert.Throws<ArgumentException>(
            () => GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token: null));
    }
}
