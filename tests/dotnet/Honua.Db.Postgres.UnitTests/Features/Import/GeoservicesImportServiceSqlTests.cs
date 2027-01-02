// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;
using NpgsqlTypes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesImportServiceSqlTests
{
    [Fact]
    public void BuildCreateTableSql_DoesNotLeaveTrailingComma()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 1,
            Name = "Test Layer",
            GeometryType = "esriGeometryPoint",
            Fields =
            [
                new GeoservicesFieldInfo
                {
                    Name = "OBJECTID",
                    Type = "esriFieldTypeOID",
                    Nullable = false
                },
                new GeoservicesFieldInfo
                {
                    Name = "Name",
                    Type = "esriFieldTypeString",
                    Length = 50,
                    Nullable = false
                }
            ]
        };

        var method = typeof(GeoservicesImportService).GetMethod(
            "BuildCreateTableSql",
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull();

        var sql = (string)method!.Invoke(null, new object[] { "honua_data", "test_table", layerInfo, 4326 })!;

        var lines = sql.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[^1].Trim().Should().Be(");");
        lines[^2].TrimEnd('\r').TrimEnd().Should().NotEndWith(",");

        sql.Should().Contain("objectid BIGSERIAL PRIMARY KEY");
        sql.Should().Contain("CREATE TABLE \"honua_data\".\"test_table\"");
        sql.Should().Contain("geom geometry(POINT, 4326)");
        sql.Should().Contain("\"name\"");
    }

    [Fact]
    public void BuildCreateTableSql_AllowsNullsForSourceFieldsWithStaleGsrNullableMetadata()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 5,
            Name = "C2 Military Operations Area",
            GeometryType = "esriGeometryPolygon",
            Fields =
            [
                new GeoservicesFieldInfo
                {
                    Name = "objectid",
                    Type = "esriFieldTypeOID",
                    Nullable = false
                },
                new GeoservicesFieldInfo
                {
                    Name = "Shape__Area",
                    Type = "esriFieldTypeDouble",
                    Nullable = false
                }
            ]
        };

        var method = typeof(GeoservicesImportService).GetMethod(
            "BuildCreateTableSql",
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull();

        var sql = (string)method!.Invoke(null, new object[] { "honua_data", "military_area", layerInfo, 4326 })!;

        sql.Should().Contain("\"shape__area\" DOUBLE PRECISION");
        sql.Should().NotContain("\"shape__area\" DOUBLE PRECISION NOT NULL");
    }

    [Fact]
    public void BuildCreateTableSql_RenamesReservedAndCollidingAttributeNames()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 2,
            Name = "Reserved",
            GeometryType = "esriGeometryPoint",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "FID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeInteger" },
                new GeoservicesFieldInfo { Name = "GEOM", Type = "esriFieldTypeString", Length = 20 },
                new GeoservicesFieldInfo { Name = "A-B", Type = "esriFieldTypeString", Length = 10 },
                new GeoservicesFieldInfo { Name = "a_b", Type = "esriFieldTypeString", Length = 10 }
            ]
        };

        var method = typeof(GeoservicesImportService).GetMethod(
            "BuildCreateTableSql",
            BindingFlags.NonPublic | BindingFlags.Static);
        var sql = (string)method!.Invoke(null, new object[] { "honua_data", "reserved_names", layerInfo, 4326 })!;

        sql.Should().Contain("objectid BIGSERIAL PRIMARY KEY");
        sql.Should().Contain("\"objectid_src\" INTEGER");
        sql.Should().Contain("\"geom_src\" VARCHAR(20)");
        sql.Should().Contain("geom geometry(POINT, 4326)");
        sql.Should().NotContain("\"objectid\" INTEGER");
        sql.Should().NotContain("\"geom\" ");
        var aB = sql.IndexOf("\"a_b\"", StringComparison.Ordinal);
        var aBSrc = sql.IndexOf("\"a_b_src\"", StringComparison.Ordinal);
        aB.Should().BeGreaterThan(0);
        aBSrc.Should().BeGreaterThan(aB);
    }

    [Fact]
    public void Map_NonSpatialGeomAttribute_KeepsGeomColumnName()
    {
        var map = GeoservicesImportColumns.Map(new GeoservicesLayerInfo
        {
            Id = 3,
            Name = "Table",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = "GEOM", Type = "esriFieldTypeString" }
            ]
        });

        map.Spatial.Should().BeFalse();
        map.Columns.Should().ContainSingle().Which.ColumnName.Should().Be("geom");
        map.Columns[0].Renamed.Should().BeFalse();
    }

    [Fact]
    public void MapReference_RemapsSubtypeAndDomainNames()
    {
        var layer = new GeoservicesLayerInfo
        {
            Id = 4,
            Name = "Domains",
            GeometryType = "esriGeometryPoint",
            GlobalIdField = "OBJECTID",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "FID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo
                {
                    Name = "OBJECTID",
                    Type = "esriFieldTypeInteger",
                    Domain = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2FieldDomain { Name = "codes" }
                }
            ]
        };
        var map = GeoservicesImportColumns.Map(layer);
        var domains = GeoservicesImportColumns.BuildFieldDomainMap(layer);

        map.MapReference("OBJECTID").Should().Be("objectid_src");
        map.MapReference("FID").Should().Be("objectid");
        domains.Should().ContainKey("objectid_src");
        domains.Should().NotContainKey("OBJECTID");
    }

    [Theory]
    [InlineData("XMIN", "xmin_src")]
    [InlineData("XMAX", "xmax_src")]
    [InlineData("CMIN", "cmin_src")]
    [InlineData("CMAX", "cmax_src")]
    [InlineData("CTID", "ctid_src")]
    [InlineData("TABLEOID", "tableoid_src")]
    public void Map_PostgresSystemColumns_AddsSrcSuffixAndWarning(string sourceName, string expectedColumn)
    {
        var layer = new GeoservicesLayerInfo
        {
            Id = 9,
            Name = "SystemColumns",
            GeometryType = "esriGeometryPoint",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = sourceName, Type = "esriFieldTypeString" }
            ]
        };

        var map = GeoservicesImportColumns.Map(layer);
        var warnings = GeoservicesImportColumns.DescribeChangedFields(layer).ToArray();

        map.MapReference(sourceName).Should().Be(expectedColumn);
        warnings.Should().ContainSingle(w => w.Contains(sourceName, StringComparison.Ordinal)
            && w.Contains(expectedColumn, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("xmin", "xmin_src")]
    [InlineData("xmax", "xmax_src")]
    [InlineData("cmin", "cmin_src")]
    [InlineData("cmax", "cmax_src")]
    [InlineData("ctid", "ctid_src")]
    [InlineData("tableoid", "tableoid_src")]
    [InlineData("XMIN", "XMIN")]
    public void WfsSanitizeColumnName_LowercasePostgresSystemColumns_AddsSrcSuffix(string sourceName, string expected)
    {
        OgcWfsImportService.SanitizeColumnName(sourceName).Should().Be(expected);
    }

    [Fact]
    public void RemapAttributeRules_RewritesCollisionReferencesAndKeepsQuotedText()
    {
        var map = GeoservicesImportColumns.Map(new GeoservicesLayerInfo
        {
            Id = 5,
            Name = "Rules",
            GeometryType = "esriGeometryPoint",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "FID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeInteger" },
                new GeoservicesFieldInfo { Name = "Name", Type = "esriFieldTypeString" },
                new GeoservicesFieldInfo { Name = "Field Name", Type = "esriFieldTypeString" }
            ]
        });

        var rules = GeoservicesImportColumns.RemapAttributeRules(
        [
            new MetadataV2AttributeRule
            {
                Name = "copy",
                FieldName = "OBJECTID",
                ScriptExpression = "return $feature.OBJECTID + $feature[\"Name\"] + $feature[\"Field Name\"] + 'keep $feature.OBJECTID';"
            },
            new MetadataV2AttributeRule
            {
                Name = "check",
                Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.FID > 0"
            }
        ], map);

        rules.Should().HaveCount(2);
        rules![0].FieldName.Should().Be("objectid_src");
        rules[0].ScriptExpression.Should().Be(
            "return $feature.objectid_src + $feature[\"Name\"] + $feature.field_name + 'keep $feature.OBJECTID';");
        rules[1].FieldName.Should().BeNull();
        rules[1].ScriptExpression.Should().Be("$feature.objectid > 0");
    }

    [Fact]
    public void RemapAttributeRules_NonObjectIdKeyAndGeometryField_RemapToObjectIdAndGeom()
    {
        var spatialMap = GeoservicesImportColumns.Map(new GeoservicesLayerInfo
        {
            Id = 6,
            Name = "SpatialRules",
            GeometryType = "esriGeometryPoint",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "FID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = "Shape", Type = "esriFieldTypeGeometry" },
                new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeInteger" },
                new GeoservicesFieldInfo { Name = "GEOM", Type = "esriFieldTypeString" }
            ]
        });

        spatialMap.MapReference("FID").Should().Be("objectid");
        spatialMap.MapReference("Shape").Should().Be("geom");
        spatialMap.MapReference("OBJECTID").Should().Be("objectid_src");
        spatialMap.MapReference("GEOM").Should().Be("geom_src");

        var rules = GeoservicesImportColumns.RemapAttributeRules(
        [
            new MetadataV2AttributeRule
            {
                Name = "oid-and-geom",
                Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.FID > 0 && $feature[\"FID\"] != null && $feature.Shape != null"
            }
        ], spatialMap);

        rules.Should().ContainSingle().Which.ScriptExpression
            .Should().Be("$feature.objectid > 0 && $feature.objectid != null && $feature.geom != null");
    }

    [Fact]
    public void MapReference_NonSpatialTable_MapsOidToObjectIdWithoutMappingGeometryToGeom()
    {
        var tableMap = GeoservicesImportColumns.Map(new GeoservicesLayerInfo
        {
            Id = 7,
            Name = "NonSpatial",
            Fields =
            [
                new GeoservicesFieldInfo { Name = "FID", Type = "esriFieldTypeOID" },
                new GeoservicesFieldInfo { Name = "Shape", Type = "esriFieldTypeGeometry" }
            ]
        });

        tableMap.MapReference("FID").Should().Be("objectid");
        tableMap.MapReference("Shape").Should().Be("shape");
    }

    [Fact]
    public void BuildGeometryInsertExpression_ForPolygon_RepairsInvalidSourceRings()
    {
        var method = typeof(GeoservicesImportService).GetMethod(
            "BuildGeometryInsertExpression",
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull();

        var expression = (string)method!.Invoke(null, ["esriGeometryPolygon", 4326])!;

        expression.Should().Contain("ST_MakeValid");
        expression.Should().Contain("ST_CollectionExtract");
        expression.Should().Contain(", 3)");
        expression.Should().StartWith("ST_Multi(");
    }

    [Fact]
    public void ConvertGsrGeometryToGeoJson_ClassifiesPolygonRingsIntoShellsAndHoles()
    {
        using var geometry = JsonDocument.Parse("""
            {
              "rings": [
                [[0,0], [0,10], [10,10], [10,0], [0,0]],
                [[2,2], [8,2], [8,8], [2,8], [2,2]],
                [[20,20], [20,30], [30,30], [30,20], [20,20]]
              ]
            }
            """);

        var geoJson = ConvertGsrGeometryToGeoJson(geometry.RootElement);

        geoJson.Should().NotBeNull();
        using var converted = JsonDocument.Parse(geoJson!);
        var root = converted.RootElement;

        root.GetProperty("type").GetString().Should().Be("MultiPolygon");
        var polygons = root.GetProperty("coordinates");
        polygons.GetArrayLength().Should().Be(2);
        polygons[0].GetArrayLength().Should().Be(2, "the first shell should retain its hole");
        polygons[1].GetArrayLength().Should().Be(1, "the disjoint shell should become a second polygon");
    }

    [Fact]
    public void ConvertGsrGeometryToGeoJson_HoleTouchingShellRightEdgeAtFirstVertex_RetainsHollowHole()
    {
        using var geometry = JsonDocument.Parse("""
            {
              "rings": [
                [[0,0], [0,10], [10,10], [10,0], [0,0]],
                [[10,5], [8,6], [8,4], [10,5]]
              ]
            }
            """);

        var geoJson = ConvertGsrGeometryToGeoJson(geometry.RootElement);
        var ewkb = GeoservicesImportService.ConvertGsrGeometryToEwkb(
            geometry.RootElement,
            new GeoservicesImportService.GeometryDimensions(),
            4326);

        geoJson.Should().NotBeNull();
        using var converted = JsonDocument.Parse(geoJson!);
        var polygons = converted.RootElement.GetProperty("coordinates");
        polygons.GetArrayLength().Should().Be(1);
        polygons[0].GetArrayLength().Should().Be(2);

        ewkb.Should().NotBeNull();
        var multiPolygon = new WKBReader().Read(ewkb!).Should().BeOfType<MultiPolygon>().Subject;
        multiPolygon.NumGeometries.Should().Be(1);
        var polygon = (Polygon)multiPolygon.GetGeometryN(0);
        polygon.NumInteriorRings.Should().Be(1);
        polygon.Area.Should().BeApproximately(98d, 1e-9);
    }

    [Fact]
    public void ConvertGsrGeometryToGeoJson_AdjacentPartTouchingShellLeftEdgeAtFirstVertex_PreservesBothParts()
    {
        using var geometry = JsonDocument.Parse("""
            {
              "rings": [
                [[0,0], [0,10], [10,10], [10,0], [0,0]],
                [[0,5], [-2,4], [-2,6], [0,5]]
              ]
            }
            """);

        var geoJson = ConvertGsrGeometryToGeoJson(geometry.RootElement);
        var ewkb = GeoservicesImportService.ConvertGsrGeometryToEwkb(
            geometry.RootElement,
            new GeoservicesImportService.GeometryDimensions(),
            4326);

        geoJson.Should().NotBeNull();
        using var converted = JsonDocument.Parse(geoJson!);
        var polygons = converted.RootElement.GetProperty("coordinates");
        polygons.GetArrayLength().Should().Be(2);
        polygons[0].GetArrayLength().Should().Be(1);
        polygons[1].GetArrayLength().Should().Be(1);

        ewkb.Should().NotBeNull();
        var multiPolygon = new WKBReader().Read(ewkb!).Should().BeOfType<MultiPolygon>().Subject;
        multiPolygon.NumGeometries.Should().Be(2);
        multiPolygon.Area.Should().BeApproximately(102d, 1e-9);
    }

    [Theory]
    [InlineData(
        "[[0,0],[10,0],[10,10],[0,10],[0,0]], [[4,4],[4,6],[6,6],[6,4],[4,4]]",
        1,
        96d)]
    [InlineData(
        "[[0,0],[10,0],[10,10],[0,10],[0,0]], [[20,0],[30,0],[30,10],[20,10],[20,0]], [[4,4],[4,6],[6,6],[6,4],[4,4]], [[24,4],[24,6],[26,6],[26,4],[24,4]]",
        2,
        192d)]
    public void ConvertGsrGeometry_CounterClockwiseShellsWithClockwiseHoles_KeepsEveryHoleHollow(
        string rings,
        int expectedPolygons,
        double expectedArea)
    {
        using var geometry = JsonDocument.Parse($$"""{"rings":[{{rings}}]}""");

        var geoJson = ConvertGsrGeometryToGeoJson(geometry.RootElement);
        var ewkb = GeoservicesImportService.ConvertGsrGeometryToEwkb(
            geometry.RootElement,
            new GeoservicesImportService.GeometryDimensions(),
            4326);

        geoJson.Should().NotBeNull();
        using var converted = JsonDocument.Parse(geoJson!);
        converted.RootElement.GetProperty("coordinates").EnumerateArray()
            .Should().HaveCount(expectedPolygons)
            .And.OnlyContain(polygon => polygon.GetArrayLength() == 2);

        ewkb.Should().NotBeNull();
        var multiPolygon = new WKBReader().Read(ewkb!).Should().BeOfType<MultiPolygon>().Subject;
        multiPolygon.IsValid.Should().BeTrue();
        multiPolygon.Geometries.Cast<Polygon>()
            .Should().HaveCount(expectedPolygons)
            .And.OnlyContain(polygon => polygon.NumInteriorRings == 1);
        multiPolygon.Area.Should().BeApproximately(expectedArea, 1e-9);
    }

    private static string? ConvertGsrGeometryToGeoJson(JsonElement geometry)
        => GeoservicesImportService.ConvertEsriGeometryToGeoJson(geometry);

    [Theory]
    [InlineData("99999999999999999")]
    [InlineData("-99999999999999999")]
    [InlineData("1.5")]
    public void ConvertJsonValue_OutOfRangeOrNonIntegerDate_ReturnsNull(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        var method = typeof(GeoservicesImportService).GetMethod(
            "ConvertJsonValue",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var converted = method!.Invoke(null, [document.RootElement, "esriFieldTypeDate"]);

        converted.Should().BeNull();
    }

    [Fact]
    public void SetFeatureParameters_ZEnabledLayerWith3DPoint_DoesNotFlagHigherDimension()
    {
        var logger = CreateEnabledServiceLogger();
        var layer = BuildZPointLayer(10, "ElevationPointsZ");
        using var geomDoc = JsonDocument.Parse("""{"x": -157.1, "y": 21.3, "z": 12.5}""");

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeFalse();
        outcome.GeometryUnconverted.Should().BeFalse();
        outcome.HigherDimension.Should().BeFalse();
        outcome.GeomParam.Should().BeOfType<byte[]>();
    }

    [Fact]
    public void SetFeatureParameters_2DLayerWith3DPoint_FlagsHigherDimension()
    {
        var logger = CreateEnabledServiceLogger();
        var layer = Build2DPointLayer(10, "ElevationPoints2D");
        using var geomDoc = JsonDocument.Parse("""{"x": -157.1, "y": 21.3, "z": 12.5}""");

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeFalse();
        outcome.GeometryUnconverted.Should().BeFalse();
        outcome.HigherDimension.Should().BeTrue();
        outcome.GeomParam.Should().BeOfType<byte[]>();
    }

    [Fact]
    public void SetFeatureParameters_MEnabledPolylineWithMVertices_DoesNotFlagHigherDimension()
    {
        var logger = CreateEnabledServiceLogger();
        var layer = Build2DPointLayer(10, "MeasuredLines") with
        {
            GeometryType = "esriGeometryPolyline",
            HasZ = false,
            HasM = true
        };
        using var geomDoc = JsonDocument.Parse("""{"hasM": true, "paths": [[[-157.1, 21.3, 100.0], [-157.2, 21.4, 200.0]]]}""");

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeFalse();
        outcome.GeometryUnconverted.Should().BeFalse();
        outcome.HigherDimension.Should().BeFalse();
        outcome.GeomParam.Should().BeOfType<byte[]>();
    }

    [Fact]
    public void SetFeatureParameters_ZOnlyLayerWithMOrdinate_FlagsHigherDimension()
    {
        var logger = CreateEnabledServiceLogger();
        var layer = BuildZPointLayer(10, "ElevationPointsZOnly");
        using var geomDoc = JsonDocument.Parse("""{"x": -157.1, "y": 21.3, "z": 12.5, "m": 4.0}""");

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeFalse();
        outcome.GeometryUnconverted.Should().BeFalse();
        outcome.HigherDimension.Should().BeTrue();
        outcome.GeomParam.Should().BeOfType<byte[]>();
    }

    [Fact]
    public void FeatureInsertFailed_LogAndInsertResult_SurfaceObjectIdTableAndException()
    {
        var logType = typeof(GeoservicesImportService).GetNestedType("Log", BindingFlags.NonPublic)!;
        var method = logType.GetMethod("FeatureInsertFailed", BindingFlags.Public | BindingFlags.Static)!;
        method.GetParameters().Select(static p => p.ParameterType)
            .Should().Equal(typeof(ILogger), typeof(string), typeof(string), typeof(Exception));

        var logger = CreateEnabledServiceLogger();
        var failure = new FormatException("bad date");
        method.Invoke(null, [logger, "parcels_tbl", "404", failure]);

        var entry = ReadLogCalls(logger).Should().ContainSingle(args => ((EventId)args[1]!).Id == 7828).Subject;
        ((LogLevel)entry[0]!).Should().Be(LogLevel.Debug);
        entry[3].Should().BeSameAs(failure);
        entry[2]!.ToString().Should().Contain("parcels_tbl").And.Contain("404");

        var batchResult = new GeoservicesImportService.InsertFeaturesResult(
            Inserted: 10,
            Failed: 7,
            ObjectIdMap: [],
            FirstFailureReason: "value rejected by the target database (SQLSTATE 22003)")
        {
            FailedObjectIds = [101, 102, 103, 104, 105]
        };
        var warning = GeoservicesImportService.FormatBatchInsertFailureWarning("Batch 1", batchResult);
        warning.Should().Contain("7 features failed to insert")
            .And.Contain("101, 102, 103, 104, 105, ...")
            .And.Contain("SQLSTATE 22003");
    }

    [Theory]
    [InlineData("""{"x":"NaN","y":"NaN"}""")]
    [InlineData("""{"x":null,"y":null}""")]
    [InlineData("""{"x":null}""")]
    [InlineData("""{"x":"NaN"}""")]
    [InlineData("""{"x":"NaN","y":10}""")]
    [InlineData("""{"x":10,"y":null}""")]
    public void SetFeatureParameters_2DEmptyPointPayload_TreatsGeometryAsAbsentWithoutConversionLoss(string geometryJson)
    {
        var logger = CreateEnabledServiceLogger();
        var layer = Build2DPointLayer(11, "EmptyPoints2D");
        using var geomDoc = JsonDocument.Parse(geometryJson);

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeTrue();
        outcome.GeometryUnconverted.Should().BeFalse();
        outcome.HigherDimension.Should().BeFalse();
        outcome.GeomParam.Should().Be(DBNull.Value);
        ReadLogCalls(logger).Should().NotContain(args => ((EventId)args[1]!).Id == 7830);
    }

    [Theory]
    [InlineData("""{"x":"NaN","y":"NaN","z":"NaN"}""")]
    [InlineData("""{"x":null,"y":null,"z":null}""")]
    public void SetFeatureParameters_ZEnabledEmptyPointPayload_TreatsGeometryAsAbsentWithoutConversionLoss(string geometryJson)
    {
        var logger = CreateEnabledServiceLogger();
        var layer = BuildZPointLayer(11, "EmptyPointsZ");
        using var geomDoc = JsonDocument.Parse(geometryJson);

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeTrue();
        outcome.GeometryUnconverted.Should().BeFalse();
        outcome.HigherDimension.Should().BeFalse();
        outcome.GeomParam.Should().Be(DBNull.Value);
        ReadLogCalls(logger).Should().NotContain(args => ((EventId)args[1]!).Id == 7830);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"x":"abc","y":10}""")]
    [InlineData("""{"x":"NaN","y":"abc"}""")]
    public void SetFeatureParameters_MalformedGeometryPayload_StillRecordsGeometryUnconverted(string geometryJson)
    {
        var logger = CreateEnabledServiceLogger();
        var layer = Build2DPointLayer(12, "MalformedPoints");
        using var geomDoc = JsonDocument.Parse(geometryJson);

        var outcome = InvokeSetFeatureParameters(logger, layer, new GeoServicesSourceFeature { Geometry = geomDoc.RootElement });

        outcome.GeometryAbsent.Should().BeFalse();
        outcome.GeometryUnconverted.Should().BeTrue();
        outcome.GeomParam.Should().Be(DBNull.Value);
        ReadLogCalls(logger).Should().Contain(args => ((EventId)args[1]!).Id == 7830);
    }

    private static GeoservicesLayerInfo Build2DPointLayer(int id, string name) => new()
    {
        Id = id,
        Name = name,
        GeometryType = "esriGeometryPoint",
        HasZ = false,
        Fields = [new GeoservicesFieldInfo { Name = "OBJECTID", Type = "esriFieldTypeOID" }]
    };

    private static GeoservicesLayerInfo BuildZPointLayer(int id, string name) =>
        Build2DPointLayer(id, name) with { HasZ = true };

    private static ILogger<GeoservicesImportService> CreateEnabledServiceLogger()
    {
        var logger = Substitute.For<ILogger<GeoservicesImportService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static object?[][] ReadLogCalls(ILogger<GeoservicesImportService> logger) =>
        logger.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(static call => call.GetArguments())
            .ToArray();

    private static (bool GeometryAbsent, bool GeometryUnconverted, bool HigherDimension, object? GeomParam) InvokeSetFeatureParameters(
        ILogger<GeoservicesImportService> logger,
        GeoservicesLayerInfo layer,
        GeoServicesSourceFeature feature)
    {
        using var httpClient = new HttpClient(new UnusedHttpHandler());
        var service = new GeoservicesImportService(
            new GeoServicesRestClient(httpClient, NullLogger<GeoServicesRestClient>.Instance),
            new UnusedConnectionProvider(),
            new UnusedCrsRegistry(),
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            logger,
            new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance));

        using var cmd = new NpgsqlCommand();
        cmd.Parameters.Add("geom", NpgsqlDbType.Bytea).Value = DBNull.Value;
        var shapeType = typeof(GeoservicesImportService).GetNestedType("FeatureRowShape", BindingFlags.NonPublic)!;
        var shape = Activator.CreateInstance(shapeType, Array.Empty<GeoservicesFieldInfo>(), layer, "test_table")!;
        shapeType.GetProperty("TargetSrid")!.SetValue(shape, 4326);

        var method = typeof(GeoservicesImportService).GetMethod(
            "SetFeatureParameters",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var (absent, unconverted, higherDimension) = ((bool, bool, bool))method.Invoke(service, [cmd, feature, shape])!;
        return (absent, unconverted, higherDimension, cmd.Parameters["geom"].Value);
    }

    private sealed class UnusedHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class UnusedConnectionProvider : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => "Host=localhost;Database=unused";
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
    }

    private sealed class UnusedCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);
        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);
        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
    }
}
