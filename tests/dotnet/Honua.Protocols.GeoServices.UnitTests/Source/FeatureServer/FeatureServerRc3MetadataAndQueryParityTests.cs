// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.IO.Pipelines;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Parquet;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerRc3MetadataAndQueryParityTests
{
    [UnitTest]
    public async Task StreamAsGeoServicesJsonAsync_HasZAndHasM_ReflectActualFeatureOrdinates()
    {
        var formatter = new StreamingQueryFormatter(Options.Create(new LimitsOptions()));
        var layer = CreatePointLayer();
        var wkb2D = new WKBWriter().Write(new Point(1.2345, 2.3456));
        var wkb3D = GeoServicesGeometryConverter.WriteWkb(new Point(new CoordinateZ(1.2345, 2.3456, 42.789)));

        using var doc2D = await StreamGeoServicesJsonAsync(formatter, layer, Feature.Create(1, wkb2D, EmptyAttrs));
        doc2D.RootElement.TryGetProperty("hasZ", out _).Should().BeFalse();
        doc2D.RootElement.TryGetProperty("hasM", out _).Should().BeFalse();

        using var doc3D = await StreamGeoServicesJsonAsync(formatter, layer, Feature.Create(2, wkb3D, EmptyAttrs));
        doc3D.RootElement.GetProperty("hasZ").GetBoolean().Should().BeTrue();
        doc3D.RootElement.TryGetProperty("hasM", out _).Should().BeFalse();
    }

    [UnitTest]
    public void ComputeClassBreaksFromNormalizedFeatures_UsesRatiosAndSkipsZeroDenominators()
    {
        Feature[] items =
        [
            Feature.Create(1, null, EmptyAttrs.Add("pop", 200d).Add("area", 100d)), // ratio 2
            Feature.Create(2, null, EmptyAttrs.Add("pop", 100d).Add("area", 10d)),  // ratio 10
            Feature.Create(3, null, EmptyAttrs.Add("pop", 300d).Add("area", 10d)),  // ratio 30
            Feature.Create(4, null, EmptyAttrs.Add("pop", 999d).Add("area", 0d))    // skipped
        ];
        var spec = new FeatureServerQueryHandler.NormalizedClassBreakSpec
        {
            ClassificationField = "pop",
            NormalizationField = "area",
            FieldType = MetadataV2FieldType.Double,
            Method = FeatureServerQueryHandler.ClassificationMethod.EqualInterval,
            BreakCount = 2
        };

        var (minValue, breaks) = FeatureServerQueryHandler.ComputeClassBreaksFromNormalizedFeatures(items, spec);

        minValue.Should().Be(2d);
        breaks.Should().Equal(16d, 30d);
    }

    [UnitTest]
    public void FormatValueForField_BooleanAndTemporalFields_MatchQueryWireValues()
    {
        FeatureServerQueryHandler.FormatValueForField(true, MetadataV2FieldType.Boolean).Should().Be("1");
        FeatureServerQueryHandler.FormatValueForField(false, MetadataV2FieldType.Boolean).Should().Be("0");

        var utc = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
        FeatureServerQueryHandler.FormatValueForField(utc, MetadataV2FieldType.DateTime)
            .Should().Be(utc.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        FeatureServerQueryHandler.FormatValueForField(new DateOnly(2024, 1, 2), MetadataV2FieldType.Date)
            .Should().Be("2024-01-02");
    }

    [UnitTest]
    public void ValidateQueryLimits_ResultOffsetWithoutRecordCount_UsesMaxRecordCount()
    {
        var limits = new LimitsOptions
        {
            Query = new QueryLimits { DefaultRecordCount = 500, MaxRecordCount = 2500, MaxOffset = 2_000_000 }
        };
        var validator = new FeatureQueryValidator(new CommonQueryValidator(Options.Create(limits)));

        var withOffset = validator.ValidateQueryLimits(new QueryParameters { ResultOffset = 1_500_000 });
        withOffset.IsValid.Should().BeTrue(withOffset.ErrorMessage);
        withOffset.ValidatedParameters!.ResultOffset.Should().Be(1_500_000);
        withOffset.ValidatedParameters.ResultRecordCount.Should().Be(2500);

        var withoutOffset = validator.ValidateQueryLimits(new QueryParameters());
        withoutOffset.IsValid.Should().BeTrue();
        withoutOffset.ValidatedParameters!.ResultRecordCount.Should().Be(500);
    }

    [UnitTest]
    public void ValidateQueryLimits_ReturnIdsOnly_PreservesOffsetAndRecordCount()
    {
        var validator = new FeatureQueryValidator(new CommonQueryValidator(Options.Create(new LimitsOptions())));

        var paged = validator.ValidateQueryLimits(new QueryParameters
        {
            ReturnIdsOnly = true,
            ResultOffset = 10,
            ResultRecordCount = 25
        });

        paged.IsValid.Should().BeTrue(paged.ErrorMessage);
        paged.ValidatedParameters!.ResultOffset.Should().Be(10);
        paged.ValidatedParameters.ResultRecordCount.Should().Be(25);

        var unbounded = validator.ValidateQueryLimits(new QueryParameters { ReturnIdsOnly = true });
        unbounded.IsValid.Should().BeTrue();
        unbounded.ValidatedParameters!.ResultOffset.Should().BeNull();
        unbounded.ValidatedParameters.ResultRecordCount.Should().BeNull();
    }

    [UnitTest]
    public void TryParseQueryParameters_AcceptsHavingClauseAndRelationParam()
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["havingClause"] = "COUNT(objectid) > 2",
            ["spatialRel"] = "esriSpatialRelRelation",
            ["relationParam"] = "t********"
        };

        var parsed = FeatureServerEndpoints.TryParseQueryParameters(values, out var parameters, out var error);

        parsed.Should().BeTrue(error);
        parameters.Having.Should().Be("COUNT(objectid) > 2");
        parameters.SpatialRel.Should().Be("esriSpatialRelRelation");
        parameters.RelationParam.Should().Be("t********");
        GeoServicesRequestValueHelpers.LayerQueryAllowedParameters.Should().Contain("havingClause");
        GeoServicesRequestValueHelpers.LayerQueryAllowedParameters.Should().Contain("relationParam");
    }

    [UnitTest]
    public void BuildSpatialFilter_RelationSpatialRel_ValidatesAndNormalizesPattern()
    {
        var filter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelRelation", RelationParam = "ff*ff****" },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);

        filter.SpatialRelationship.Should().Be(SpatialRelationship.Relation);
        filter.RelationPattern.Should().Be("FF*FF****");

        var missing = () => GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelRelation" },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);
        missing.Should().Throw<ArgumentException>().WithMessage("*relationParam*");

        var invalid = () => GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            new QueryParameters { SpatialRel = "esriSpatialRelRelation", RelationParam = "BAD" },
            new GeoServicesGeometry { X = 0, Y = 0 },
            4326);
        invalid.Should().Throw<ArgumentException>().WithMessage("*DE-9IM*");
    }

    [UnitTheory]
    [InlineData(4326)]
    [InlineData(2263)]
    [InlineData(32610)]
    public void CreateGeoServicesEffectiveLimits_MaxAllowableOffset_IsAppliedInOutputSridUnits(int outSrid)
    {
        var limits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            new GeometryLimits(),
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                MaxAllowableOffset = 0.1d,
                GeometrySrid = outSrid
            });
        var line = new GeometryFactory().CreateLineString(
            [new Coordinate(0, 0), new Coordinate(0.5, 0.05), new Coordinate(1, 0)]);

        var simplified = GeometryOutputProcessor.ApplyLimits(line, limits);

        simplified.Should().NotBeNull();
        simplified!.NumPoints.Should().Be(2);
    }

    [UnitTest]
    public async Task GeometryPrecision_RoundsXYOnly_InJsonAndGeoJson()
    {
        var (formatter, layer, page) = CreatePrecisionFixture();

        var (jsonObj, _) = await formatter.FormatQueryResultAsync(
            page, layer, "json", true, 4326, returnZ: true, returnM: true, geometryPrecision: 1, maxAllowableOffset: null);
        var jsonGeom = ((QueryResponse)jsonObj).Features![0].Geometry!;
        jsonGeom.X.Should().Be(12.3);
        jsonGeom.Y.Should().Be(34.6);
        jsonGeom.Z.Should().Be(100.12345);
        jsonGeom.M.Should().Be(55.6789);

        var (geoJsonObj, _) = await formatter.FormatQueryResultAsync(
            page, layer, "geojson", true, 4326, returnZ: true, returnM: false, geometryPrecision: 1, maxAllowableOffset: null);
        var coords = (double[])((GeoJsonFeatureSet)geoJsonObj).Features[0].Geometry!.Coordinates!;
        coords[0].Should().Be(12.3);
        coords[1].Should().Be(34.6);
        coords[2].Should().Be(100.12345);
    }

    [UnitTest]
    public async Task GeometryPrecision_RoundsXYOnly_InParquetAndArrow()
    {
        var (_, layer, page) = CreatePrecisionFixture();
        var geoLimits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            new GeometryLimits(),
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                PrecisionOverride = 1,
                GeometrySrid = 4326
            });

        var (parquetStream, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(
            new GeoParquetPage(page, layer),
            new GeoParquetStreamEncodingOptions
            {
                ObjectIdFieldName = "objectid",
                ReturnGeometry = true,
                OutputSrid = 4326,
                ReturnZ = true,
                ReturnM = false,
                GeometryLimits = geoLimits
            });
        await using (parquetStream)
        {
            using var reader = await ParquetReader.CreateAsync(parquetStream);
            using var rg = reader.OpenRowGroupReader(0);
            var geomCol = await rg.ReadColumnAsync(reader.Schema.DataFields.First(static f => f.Name == "geometry"));
            var decoded = new WKBReader().Read(((byte[]?[])geomCol.Data)[0]!);
            decoded.Coordinate.X.Should().Be(12.3);
            decoded.Coordinate.Y.Should().Be(34.6);
            decoded.Coordinate.Z.Should().Be(100.12345);
        }

        var (arrowGeoms, _) = GeoParquetFeatureWriter.BuildGeoArrowGeometryArray(
            page.Items, 4326, returnZ: true, returnM: false, geoLimits);
        var decodedArrow = new WKBReader().Read(arrowGeoms.GetBytes(0).ToArray());
        decodedArrow.Coordinate.X.Should().Be(12.3);
        decodedArrow.Coordinate.Y.Should().Be(34.6);
        decodedArrow.Coordinate.Z.Should().Be(100.12345);
    }

    [UnitTest]
    public void GeometryPrecision_RoundsXYOnly_OnCentroid()
    {
        var polygon = new GeometryFactory().CreatePolygon(
            [
                new CoordinateZ(0, 0, 10.12345),
                new CoordinateZ(1.2345, 0, 10.12345),
                new CoordinateZ(1.2345, 2.3456, 10.12345),
                new CoordinateZ(0, 2.3456, 10.12345),
                new CoordinateZ(0, 0, 10.12345)
            ]);
        var wkb = GeoServicesGeometryConverter.WriteWkb(polygon);
        var limits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            new GeometryLimits(),
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                PrecisionOverride = 1,
                GeometrySrid = 4326
            });

        var centroid = GeoServicesGeometryConverter.ConvertWkbToGeoServicesCentroid(wkb, 4326, limits);

        centroid.Should().NotBeNull();
        centroid!.X.Should().Be(0.6);
        centroid.Y.Should().Be(1.2);
    }

    private static (QueryFormatter Formatter, MetadataV2Object Layer, QueryResult<Feature> Page) CreatePrecisionFixture()
    {
        var point4D = new Point(new CoordinateZM(12.3456, 34.5678, 100.12345, 55.6789)) { SRID = 4326 };
        var wkb = GeoServicesGeometryConverter.WriteWkb(point4D);
        var layer = CreatePointLayer() with { Display = new MetadataV2ObjectDisplay { HasZ = true, HasM = true } };
        var limits = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(limits, new PbfQueryFormatter(limits), NullLogger<QueryFormatter>.Instance);
        return (formatter, layer, QueryResult<Feature>.Create(1, [Feature.Create(1, wkb, EmptyAttrs)]));
    }

    [UnitTest]
    public void MapLayerToResponseV2_ReadOnlyEditorTrackingDomainNamesAndTopFeatures_ReportExpectedMetadata()
    {
        var codedDomain = new MetadataV2FieldDomain
        {
            Type = "codedValue",
            Name = "status_domain",
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(1), Name = "Active" }]
        };
        var layer = CreatePointLayer() with
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.Integer, Editable = false, Domain = codedDomain },
                new MetadataV2Field { Name = "created_user", Type = MetadataV2FieldType.String, Editable = true }
            ],
            Editing = new MetadataV2ObjectEditing { CreatorField = "created_user" }
        };
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "svc" } };
        var publication = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub", Name = "pub" }, LayerIndex = 0 };
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph(), "etag", DateTimeOffset.UnixEpoch);
        var availability = new PublicationEditAvailability(snapshot, new HashSet<string>());

        var mapped = FeatureServerEndpoints.MapLayerToResponseV2(
            service, layer, publication, availability, new QueryLimits(),
            null, null, null, null, false, false, false, false);
        mapped.Fields!.First(static f => f.Name == "status").Editable.Should().BeFalse();
        mapped.Fields!.First(static f => f.Name == "created_user").Editable.Should().BeFalse();
        mapped.AdvancedQueryCapabilities!.SupportsTopFeaturesQuery.Should().BeTrue();

        var projected = FeatureServerEndpoints.ApplyLayerMetadataProjections(
            mapped,
            new FeatureServerEndpoints.LayerMetadataProjectionOptions { ReturnDomainNames = true, SupportsTopFeaturesQuery = false });
        var statusField = projected.Fields!.First(static f => f.Name == "status");
        statusField.Domain!.Name.Should().Be("status_domain");
        statusField.Domain.CodedValues.Should().BeNull();
        projected.AdvancedQueryCapabilities!.SupportsTopFeaturesQuery.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(4326, "esriDecimalDegrees")]
    [InlineData(3857, "esriMeters")]
    [InlineData(2263, "esriFeet")]
    public void ResolveGeoServicesSpatialReferenceUnits_BySrid_ReturnsExpectedUnits(int srid, string expectedUnits)
        => FeatureServerEndpoints.ResolveGeoServicesSpatialReferenceUnits(srid).Should().Be(expectedUnits);

    [UnitTheory]
    [InlineData(32610, 1.0, "esriMeters")]
    [InlineData(2901, 0.3048, "esriFeet")]
    public void ResolveGeoServicesSpatialReferenceUnits_WithProjectedFactor_ReturnsExpectedUnits(
        int srid, double linearFactor, string expectedUnits)
        => FeatureServerEndpoints.ResolveGeoServicesSpatialReferenceUnits(
                srid,
                new FeatureServerEndpoints.GeoServicesSrsUnitHint
                {
                    Kind = FeatureServerEndpoints.GeoServicesSrsKind.Projected,
                    LinearUnitFactor = linearFactor
                })
            .Should().Be(expectedUnits);

    private static readonly ImmutableDictionary<string, object?> EmptyAttrs = ImmutableDictionary<string, object?>.Empty;

    private static MetadataV2Object CreatePointLayer() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
        ],
        Spatial = new MetadataV2ObjectSpatial { SpatialReference = MetadataV2SpatialReference.Wgs84, GeometryType = MetadataV2GeometryType.Point, PrimaryGeometryField = "geom" }
    };

    private static async Task<JsonDocument> StreamGeoServicesJsonAsync(
        StreamingQueryFormatter formatter, MetadataV2Object layer, Feature feature)
    {
        var pipe = new Pipe();
        await formatter.StreamAsGeoServicesJsonAsync(
            SingleFeature(feature), layer, true, 4326, returnZ: true, returnM: true, null, null, null, false, pipe.Writer);
        await pipe.Writer.CompleteAsync();
        using var stream = pipe.Reader.AsStream();
        return await JsonDocument.ParseAsync(stream);
    }

    private static async IAsyncEnumerable<Feature> SingleFeature(Feature feature)
    {
        yield return feature;
        await Task.CompletedTask;
    }
}
