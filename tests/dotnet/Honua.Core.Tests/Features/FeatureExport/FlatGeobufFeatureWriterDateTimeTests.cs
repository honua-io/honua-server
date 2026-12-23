// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureExport;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.FeatureExport;

public sealed class FlatGeobufFeatureWriterDateTimeTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-62_135_596_800_001d)]
    [InlineData(253_402_300_799_999.9d)]
    public void Write_OutOfRangeOrNonFiniteDoubleTimestamp_DoesNotThrow(double epochMs)
    {
        var field = new MetadataV2Field { Name = "ts", Type = MetadataV2FieldType.DateTime, Nullable = true };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource:events", Name = "events" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                field
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape"
            }
        };
        var feature = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("ts", epochMs));
        var options = new FlatGeobufFeatureWriter.ExportOptions
        {
            Resource = resource,
            Query = new FeatureQuery(),
            ProjectedFields = [field]
        };

        var act = () => FlatGeobufFeatureWriter.Write([feature], options, CancellationToken.None);

        act.Should().NotThrow();
    }
}
