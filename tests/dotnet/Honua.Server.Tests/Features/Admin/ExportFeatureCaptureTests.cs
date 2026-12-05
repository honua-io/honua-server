// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportFeatureCaptureTests
{
    [UnitTest]
    public async Task Read_DuplicateIdentityValues_IsRefused()
    {
        var fields = ExportFields.Resolve(Resource(), "tmk");
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, [
                Feature("111"),
                Feature("111")
            ]));

        var read = () => ExportFeatureCapture.ReadAsync(reader, 7, fields, CancellationToken.None);

        await read.Should().ThrowAsync<ExportException>()
            .WithMessage("*Identity field 'tmk' must hold a unique, non-empty value for every feature.*");
    }

    [UnitTest]
    public async Task Read_DatelineData_UsesOrderedWgs84Envelope()
    {
        var capture = await ReadGeometryAsync("LINESTRING (179 10, -179 11)");

        capture.Bounds.Should().Equal([-179, 10, 179, 11]);
    }

    [UnitTest]
    public async Task Read_NonGeographicBounds_IsRefused()
    {
        var read = () => ReadGeometryAsync("LINESTRING (179 10, 181 11)");

        await read.Should().ThrowAsync<ExportException>().WithMessage("*finite WGS 84 bounds*");
    }

    [UnitTheory]
    [InlineData(0L, "0")]
    [InlineData(9007199254740993L, "9007199254740993")]
    public void ResolveTextObjectIdValue_CanonicalId_PreservesTheExactInteger(long id, string expected)
    {
        var feature = Feature("111") with
        {
            Id = id,
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("objectid", id)
        };

        GeoParquetFeatureWriter.ResolveTextObjectIdValue(feature, "objectid").Should().Be(expected);
    }

    [UnitTheory]
    [InlineData(null, "")]
    [InlineData("parcel-007", "parcel-007")]
    public void ResolveTextObjectIdValue_DeclaredText_PreservesTheAttribute(string? attribute, string expected)
    {
        var feature = Feature("111") with
        {
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("objectid", attribute)
        };

        GeoParquetFeatureWriter.ResolveTextObjectIdValue(feature, "objectid").Should().Be(expected);
    }

    private static Task<ExportFeatureCapture> ReadGeometryAsync(string wkt)
    {
        var reader = Substitute.For<IFeatureReader>();
        var geometry = new WKBWriter().Write(new WKTReader().Read(wkt));
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature("111") with { Geometry = geometry }]));
        return ExportFeatureCapture.ReadAsync(reader, 7, ExportFields.Resolve(Resource(), "tmk"), CancellationToken.None);
    }

    private static MetadataV2Object Resource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "parcels" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = true },
            new MetadataV2Field { Name = "tmk", Type = MetadataV2FieldType.String, Nullable = true },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "shape"
        }
    };

    private static Feature Feature(string tmk) => new()
    {
        Id = 1,
        Geometry = null,
        Attributes = new Dictionary<string, object?> { ["tmk"] = tmk }.ToImmutableDictionary()
    };
}
