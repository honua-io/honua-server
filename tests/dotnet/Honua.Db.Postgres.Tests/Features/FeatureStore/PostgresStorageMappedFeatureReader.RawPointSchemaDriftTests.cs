// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_SerialSpatialBatchWithDroppedColumn_ThrowsSourceSchemaDriftException()
    {
        await _fixture.ExecuteAsync($"ALTER TABLE {_schema}.cities DROP COLUMN population;");
        var raw = CreateReader(
            preferSerialPlan: true,
            providerOptions: new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "true" });
        var query = new FeatureQuery
        {
            Limit = 10,
            Offset = 0,
            IncludeNullGeometry = false,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [],
                Srid = 4326,
                IsSimpleEnvelope = true,
                SpatialRelationship = SpatialRelationship.Intersects,
                EnvelopeMinX = -180,
                EnvelopeMinY = -90,
                EnvelopeMaxX = 180,
                EnvelopeMaxY = 90
            }
        };

        var act = () => raw.QueryGeoServicesRawPointPageAsync(1, query);

        await act.Should().ThrowAsync<SourceSchemaDriftException>();
    }
}
