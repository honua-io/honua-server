// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Stac.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.Stac.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class StacWave4HardeningTests
{
    [Theory]
    [InlineData(new[] { 170.0, 0.0, -170.0, 0.0 })]
    [InlineData(new[] { 180.0, -10.0, -170.0, 10.0 })]
    public void CreateBboxSpatialFilter_DegenerateAntimeridianBox_ProducesValidGeometry(double[] bbox)
    {
        var filter = StacFilterHelpers.CreateBboxSpatialFilter(bbox[0], bbox[1], bbox[2], bbox[3]);

        filter.Geometry.Should().NotBeNullOrEmpty();
        var geometry = new WKBReader().Read(filter.Geometry!);
        geometry.IsValid.Should().BeTrue();
        geometry.Should().NotBeOfType<MultiPolygon>();
    }

    [Theory]
    [InlineData("item-id", "\"item-id\" = 'abc'")]
    [InlineData("my id", "\"my id\" = 'abc'")]
    [InlineData("order", "\"order\" = 'abc'")]
    public void TryBuildFieldMatch_SpecialOrKeywordColumnName_QuotesIdentifier(string columnName, string expected)
    {
        var field = new MetadataV2Field { Name = columnName, Type = MetadataV2FieldType.String };

        var built = StacItemIdWhereBuilder.TryBuildFieldMatch(field, ["abc"], out var where);

        built.Should().BeTrue();
        where.Should().Be(expected);
    }
}
