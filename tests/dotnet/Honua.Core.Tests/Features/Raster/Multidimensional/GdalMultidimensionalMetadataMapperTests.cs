// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster.Multidimensional;

public sealed class GdalMultidimensionalMetadataMapperTests
{
    // gdalmdiminfo maui_sst.nc  (NETCDF4, CF-1.8)
    private const string GoldenMdimInfo = """
    {
      "type": "group",
      "driver": "netCDF",
      "name": "/",
      "attributes": { "title": "Maui SST test cube", "Conventions": "CF-1.8" },
      "dimensions": [
        {
          "name": "time", "full_name": "/time", "size": 3, "type": "TEMPORAL",
          "indexing_variable": {
            "time": {
              "full_name": "/time", "datatype": "Float64",
              "dimensions": [ "/time" ], "dimension_size": [ 3 ],
              "attributes": { "standard_name": "time" },
              "unit": "hours since 2026-01-01 00:00:00"
            }
          }
        },
        {
          "name": "lat", "full_name": "/lat", "size": 4, "type": "HORIZONTAL_Y", "direction": "NORTH",
          "indexing_variable": {
            "lat": {
              "full_name": "/lat", "datatype": "Float64",
              "dimensions": [ "/lat" ], "dimension_size": [ 4 ],
              "attributes": { "standard_name": "latitude" },
              "unit": "degrees_north"
            }
          }
        },
        {
          "name": "lon", "full_name": "/lon", "size": 5, "type": "HORIZONTAL_X", "direction": "EAST",
          "indexing_variable": {
            "lon": {
              "full_name": "/lon", "datatype": "Float64",
              "dimensions": [ "/lon" ], "dimension_size": [ 5 ],
              "attributes": { "standard_name": "longitude" },
              "unit": "degrees_east"
            }
          }
        }
      ],
      "arrays": {
        "time": {
          "full_name": "/time", "datatype": "Float64",
          "dimensions": [ "/time" ], "dimension_size": [ 3 ],
          "attributes": { "standard_name": "time" },
          "unit": "hours since 2026-01-01 00:00:00"
        },
        "lat": {
          "full_name": "/lat", "datatype": "Float64",
          "dimensions": [ "/lat" ], "dimension_size": [ 4 ],
          "attributes": { "standard_name": "latitude" }, "unit": "degrees_north"
        },
        "lon": {
          "full_name": "/lon", "datatype": "Float64",
          "dimensions": [ "/lon" ], "dimension_size": [ 5 ],
          "attributes": { "standard_name": "longitude" }, "unit": "degrees_east"
        },
        "sst": {
          "full_name": "/sst", "datatype": "Float32",
          "dimensions": [ "/time", "/lat", "/lon" ],
          "dimension_size": [ 3, 4, 5 ],
          "block_size": [ 1, 4, 5 ],
          "attributes": {
            "standard_name": "sea_surface_temperature",
            "long_name": "Sea Surface Temperature"
          },
          "unit": "degC",
          "nodata_value": -9999,
          "structural_info": { "COMPRESS": "DEFLATE" }
        }
      },
      "structural_info": { "NC_FORMAT": "NETCDF4" }
    }
    """;

    [UnitTest]
    public void Map_AutoDiscovery_ExposesOnlyDataVariables()
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            Array.Empty<string>());

        metadata.Format.Should().Be(MultidimensionalCoverageFormat.NetCdf4);
        metadata.Variables.Should().ContainSingle()
            .Which.Name.Should().Be("sst");
    }

    [UnitTest]
    public void Map_DataVariable_CapturesStructure()
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            Array.Empty<string>());

        var sst = metadata.Variables.Single();
        sst.DataType.Should().Be("Float32");
        sst.Units.Should().Be("degC");
        sst.StandardName.Should().Be("sea_surface_temperature");
        sst.LongName.Should().Be("Sea Surface Temperature");
        sst.NoData.Should().Be(-9999d);

        sst.Dimensions.Should().HaveCount(3);
        sst.Dimensions[0].Should().Be(new MultidimensionalCoverageDimension("time", 3) { Axis = MultidimensionalAxisKind.Temporal });
        sst.Dimensions[1].Should().Be(new MultidimensionalCoverageDimension("lat", 4) { Axis = MultidimensionalAxisKind.HorizontalY });
        sst.Dimensions[2].Should().Be(new MultidimensionalCoverageDimension("lon", 5) { Axis = MultidimensionalAxisKind.HorizontalX });
    }

    [UnitTest]
    public void Map_MissingGdalAxisType_ClassifiesFromCfAttributes()
    {
        const string json = """
        {
          "type": "group",
          "dimensions": [
            {
              "name": "latitude", "full_name": "/latitude", "size": 4,
              "indexing_variable": { "latitude": { "attributes": { "standard_name": "latitude", "axis": "Y" }, "unit": "degrees_north" } }
            },
            {
              "name": "longitude", "full_name": "/longitude", "size": 4,
              "indexing_variable": { "longitude": { "attributes": { "axis": "X" }, "unit": "degrees_east" } }
            },
            {
              "name": "time", "full_name": "/time", "size": 2,
              "indexing_variable": { "time": { "attributes": { "standard_name": "time" }, "unit": "hours since 2024-01-01 00:00:00" } }
            }
          ],
          "arrays": {
            "latitude": { "full_name": "/latitude" },
            "longitude": { "full_name": "/longitude" },
            "time": { "full_name": "/time" },
            "sea_surface_temperature": {
              "full_name": "/sea_surface_temperature", "datatype": "Float32",
              "dimensions": [ "/time", "/latitude", "/longitude" ],
              "dimension_size": [ 2, 4, 4 ]
            }
          }
        }
        """;

        var metadata = GdalMultidimensionalMetadataMapper.Map(
            json, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());

        var variable = metadata.Variables.Should().ContainSingle().Subject;
        variable.Dimensions.Select(dimension => dimension.Axis).Should().Equal(
            MultidimensionalAxisKind.Temporal,
            MultidimensionalAxisKind.HorizontalY,
            MultidimensionalAxisKind.HorizontalX);
    }

    [UnitTest]
    public void Map_DataVariable_CapturesChunkLayout()
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            Array.Empty<string>());

        var chunk = metadata.Variables.Single().ChunkLayout;
        chunk.Should().NotBeNull();
        chunk!.ChunkShape.Should().Equal(1L, 4L, 5L);
        chunk.Compression.Should().Be("deflate");
        chunk.ShuffleFilter.Should().BeFalse();
    }

    [UnitTest]
    public void Map_GeographicAxes_InfersWgs84()
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            Array.Empty<string>());

        metadata.Srid.Should().Be(4326);
    }

    [UnitTest]
    public void Map_ExtentAndRanges_DeferredToEnrichmentPass()
    {
        // gdalmdiminfo does not emit coordinate values, so spatial extent,
        // resolution, and temporal/vertical bounds are populated by the
        // convert-time enrichment pass — not by this structural mapper.
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            Array.Empty<string>());

        metadata.Extent.Should().BeNull();
        metadata.Resolution.Should().Be((0d, 0d));
        metadata.Temporal.Should().BeNull();
        metadata.Vertical.Should().BeNull();
    }

    [UnitTest]
    public void Map_DeclaredVariables_FiltersToSelection()
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            new[] { "sst" });

        metadata.Variables.Should().ContainSingle().Which.Name.Should().Be("sst");
    }

    [UnitTest]
    public void Map_DeclaredVariables_NoMatch_Throws()
    {
        var act = () => GdalMultidimensionalMetadataMapper.Map(
            GoldenMdimInfo,
            MultidimensionalCoverageFormat.NetCdf4,
            new[] { "does_not_exist" });

        act.Should().Throw<MultidimensionalCoverageUnsupportedLayoutException>()
            .Which.Message.Should().Contain("declared variables");
    }

    [UnitTest]
    public void Map_InvalidJson_Throws()
    {
        var act = () => GdalMultidimensionalMetadataMapper.Map(
            "not json at all",
            MultidimensionalCoverageFormat.NetCdf4,
            Array.Empty<string>());

        act.Should().Throw<MultidimensionalCoverageUnsupportedLayoutException>();
    }

    [UnitTest]
    public void Map_NullOrNonNumericPackingProperties_PreservesDataTypeAndNoData()
    {
        const string json = """
        {
          "type": "group",
          "dimensions": [
            { "name": "lat", "full_name": "/lat", "size": 2, "indexing_variable": { "lat": { "attributes": { "axis": "Y" } } } },
            { "name": "lon", "full_name": "/lon", "size": 2, "indexing_variable": { "lon": { "attributes": { "axis": "X" } } } }
          ],
          "arrays": {
            "lat": { "full_name": "/lat" },
            "lon": { "full_name": "/lon" },
            "temp": {
              "full_name": "/temp",
              "datatype": "Int16",
              "nodata_value": -9999,
              "scale": null,
              "offset": "not-a-number",
              "attributes": { "scale_factor": null, "add_offset": false },
              "dimensions": [ "/lat", "/lon" ],
              "dimension_size": [ 2, 2 ]
            }
          }
        }
        """;

        var metadata = GdalMultidimensionalMetadataMapper.Map(
            json, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());

        var variable = metadata.Variables.Should().ContainSingle().Subject;
        variable.DataType.Should().Be("Int16");
        variable.NoData.Should().Be(-9999d);
    }

    [UnitTest]
    public void UnsupportedLayoutException_ProblemCode_MatchesContract()
    {
        MultidimensionalCoverageUnsupportedLayoutException.ProblemCode
            .Should().Be("HONUA-COV-HDF-UNSUPPORTED-LAYOUT");
    }

    [Theory]
    [InlineData("\"scale\":0.0015,\"offset\":270")]
    [InlineData("\"attributes\":{\"scale_factor\":0.0015,\"add_offset\":270}")]
    [Trait("Tier", "Fast")]
    public void Map_PackedVariable_DescribesItsPhysicalValues(string packing)
    {
        var json = $$"""
            {"type":"group","name":"/","arrays":{"t2m":{"datatype":"Int16","dimensions":["/time"],"dimension_size":[3],
             "unit":"K","nodata_value":-32768,{{packing}}} } }
            """;

        var variable = GdalMultidimensionalMetadataMapper.Map(json, MultidimensionalCoverageFormat.NetCdf4, [])
            .Variables.Should().ContainSingle().Subject;

        variable.DataType.Should().Be("Float64");
        variable.NoData.Should().BeNull("the stored sentinel is not a physical value");
    }

    private const string NestedGroupsConventionsJson = """
    {
      "type": "group",
      "name": "/",
      "attributes": { "Conventions": "CF-1.8" },
      "dimensions": [
        { "name": "time", "full_name": "/time", "size": 2, "type": "TEMPORAL", "indexing_variable": { "time": { "full_name": "/time", "attributes": { "standard_name": "time", "calendar": "gregorian" }, "unit": "hours since 2024-01-01 00:00:00" } } },
        { "name": "level", "full_name": "/level", "size": 3, "type": "VERTICAL", "direction": "DOWN", "indexing_variable": { "level": { "full_name": "/level", "attributes": { "standard_name": "air_pressure", "positive": "down" }, "unit": "hPa" } } },
        { "name": "y", "full_name": "/y", "size": 4, "type": "HORIZONTAL_Y" },
        { "name": "x", "full_name": "/x", "size": 4, "type": "HORIZONTAL_X" }
      ],
      "arrays": {
        "crs": { "full_name": "/crs", "datatype": "Int32", "dimensions": [], "attributes": { "grid_mapping_name": "mercator" } },
        "sst": {
          "full_name": "/sst", "datatype": "Float32", "dimensions": ["/time", "/level", "/y", "/x"], "dimension_size": [2, 3, 4, 4],
          "srs": { "wkt": "PROJCRS[\"WGS 84 / Pseudo-Mercator\",BASEGEOGCRS[\"WGS 84\"],ID[\"EPSG\",3857]]" },
          "attributes": { "grid_mapping": "crs" }, "unit": "degC"
        }
      },
      "groups": {
        "diagnostics": {
          "name": "diagnostics",
          "arrays": {
            "quality_flag": { "full_name": "/diagnostics/quality_flag", "datatype": "Int16", "dimensions": ["/time", "/y", "/x"], "dimension_size": [2, 4, 4], "block_size": [1, 4, 4] }
          }
        }
      }
    }
    """;

    [UnitTest]
    public void Map_NestedGroupsAndConventions_ExtractsHierarchyCrsTemporalAndVerticalDetails()
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            NestedGroupsConventionsJson, MultidimensionalCoverageFormat.NetCdf4, []);

        metadata.Srid.Should().Be(3857);
        metadata.Groups.Should().HaveCount(2);
        metadata.Groups![0].Path.Should().Be("/");
        metadata.Groups[0].ChildGroups.Should().Equal("/diagnostics");
        metadata.Groups[1].Path.Should().Be("/diagnostics");
        metadata.Groups[1].Variables.Should().Equal("quality_flag");
        metadata.Variables.Select(v => v.FullName).Should().Equal("/sst", "/diagnostics/quality_flag");
        metadata.Conventions!.CfVersion.Should().Be("1.8");
        metadata.Conventions.Crs!.Authority.Should().Be("EPSG");
        metadata.Conventions.Crs.Code.Should().Be("3857");
        metadata.Conventions.Crs.GridMappingName.Should().Be("mercator");
        metadata.Conventions.Temporal!.Calendar.Should().Be("gregorian");
        metadata.Conventions.Vertical!.Positive.Should().Be("down");
    }

    [UnitTest]
    public void Map_UnsupportedMeshConvention_ThrowsWithStableProblemCode()
    {
        const string json = """
        {"type":"group","name":"/","attributes":{"Conventions":"CF-1.8 UGRID-1.0"},"arrays":{"mesh":{"datatype":"Float32","dimensions":["/node"],"dimension_size":[10]}}}
        """;

        var act = () => GdalMultidimensionalMetadataMapper.Map(json, MultidimensionalCoverageFormat.NetCdf4, []);

        act.Should().Throw<MultidimensionalCoverageUnsupportedLayoutException>()
            .Which.Code.Should().Be(MultidimensionalCoverageProblemCodes.UnsupportedConvention);
    }

    [UnitTest]
    public void Map_UnsupportedDataTypeOnly_ThrowsWithStableProblemCode()
    {
        const string json = """
        {"type":"group","name":"/","arrays":{"stations":{"datatype":{"type":"compound","name":"station_t"},"dimensions":["/n"],"dimension_size":[4]}}}
        """;

        var act = () => GdalMultidimensionalMetadataMapper.Map(json, MultidimensionalCoverageFormat.CloudOptimizedHdf5, []);

        act.Should().Throw<MultidimensionalCoverageUnsupportedLayoutException>()
            .Which.Code.Should().Be(MultidimensionalCoverageProblemCodes.UnsupportedDataType);
    }

    [UnitTest]
    public void Map_MixedSupportedAndUnsupportedVariables_RecordsTypedOmissionForSkippedVariable()
    {
        const string json = """
        {
          "type": "group", "name": "/", "attributes": { "Conventions": "CF-1.8" },
          "dimensions": [{ "name": "time", "full_name": "/time", "size": 2, "type": "TEMPORAL", "indexing_variable": { "time": { "full_name": "/time", "attributes": { "calendar": "360_day" }, "unit": "days since 2020-01-01" } } }],
          "arrays": {
            "sst": { "full_name": "/sst", "datatype": "Float32", "dimensions": ["/time"], "dimension_size": [2] },
            "labels": { "full_name": "/labels", "datatype": "String", "dimensions": ["/time"], "dimension_size": [2] }
          }
        }
        """;

        var metadata = GdalMultidimensionalMetadataMapper.Map(json, MultidimensionalCoverageFormat.NetCdf4, []);

        metadata.Variables.Should().ContainSingle().Which.Name.Should().Be("sst");
        metadata.Omissions.Should().NotBeNull();
        metadata.Omissions!.Select(o => o.Code).Should().Contain(["unsupported_variable_datatype", "non_gregorian_calendar"]);
    }

    [UnitTest]
    public void Map_ExcessiveGroupNesting_ThrowsUnsupportedStructureProblemCode()
    {
        var nested = """{"name":"leaf","arrays":{"v":{"datatype":"Float32","dimensions":["/x"],"dimension_size":[2]}}}""";
        for (var i = 0; i < 18; i++)
        {
            nested = "{\"name\":\"g" + i + "\",\"groups\":{\"g" + i + "\":" + nested + "}}";
        }

        var act = () => GdalMultidimensionalMetadataMapper.Map(nested, MultidimensionalCoverageFormat.CloudOptimizedHdf5, []);

        act.Should().Throw<MultidimensionalCoverageUnsupportedLayoutException>()
            .Which.Code.Should().Be(MultidimensionalCoverageProblemCodes.UnsupportedStructure);
    }
}
