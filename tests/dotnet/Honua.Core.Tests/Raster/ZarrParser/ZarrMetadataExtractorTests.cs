// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Formats;
using NSubstitute;
using Xunit;

namespace Honua.Core.Tests.Raster.ZarrParser;

public class ZarrMetadataExtractorTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_ConsolidatedGroupWithoutVariablesManifest_DiscoversArrays()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "stores/gdal",
            rows: 4,
            cols: 4,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => r + c,
            srid: 4326,
            xMin: -180,
            yMin: -90,
            xMax: 180,
            yMax: 90);
        objects["stores/gdal/.zattrs"] = "{}"u8.ToArray();
        objects["stores/gdal/.zmetadata"] = Encoding.UTF8.GetBytes(
            "{\"zarr_consolidated_format\":1,\"metadata\":{\"temperature/.zarray\":{}}}");

        var metadata = await new ZarrMetadataExtractor()
            .ReadMetadataAsync(new InMemoryZarrRangeReader(objects), "bucket", "stores/gdal");

        metadata.Arrays.Should().ContainSingle().Which.Name.Should().Be("temperature");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_LargeConsolidatedMetadata_IsNotTruncated()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "stores/large-metadata", rows: 4, cols: 4, chunkRows: 4, chunkCols: 4,
            sample: (r, c) => r + c, srid: 4326, xMin: -180, yMin: -90, xMax: 180, yMax: 90);
        objects["stores/large-metadata/.zattrs"] = Encoding.UTF8.GetBytes("{}");
        objects["stores/large-metadata/.zmetadata"] = Encoding.UTF8.GetBytes(
            "{\"zarr_consolidated_format\":1,\"metadata\":{\"temperature/.zarray\":{},\"padding\":\""
            + new string('x', 70_000) + "\"}}");

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", "stores/large-metadata");

        metadata.Arrays.Should().ContainSingle().Which.Name.Should().Be("temperature");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_SingleArrayUncompressed_DiscoversShapeAndDtype()
    {
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "stores/example",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 10 + c);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/example");

        metadata.Arrays.Should().HaveCount(1);
        var array = metadata.Arrays[0];
        array.Name.Should().Be("example");
        array.RelativePath.Should().BeEmpty();
        array.Shape.Should().Equal(8, 8);
        array.Chunks.Should().Equal(4, 4);
        array.DataType.Should().Be("<f4");
        array.Compressor.Should().BeNull();
        metadata.ZarrFormat.Should().Be(ZarrFormatVersion.V2);
        metadata.PrimaryVariable.Should().Be("example");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_GroupWithCrsAndExtent_PopulatesGeoreferencing()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "stores/grouped",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => r + c,
            srid: 4326,
            xMin: -180,
            yMin: -90,
            xMax: 180,
            yMax: 90);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/grouped");

        metadata.Srid.Should().Be(4326);
        metadata.Extent.XMin.Should().Be(-180);
        metadata.Extent.YMax.Should().Be(90);
        metadata.PrimaryVariable.Should().Be("temperature");
        metadata.Arrays.Should().HaveCount(1);
        metadata.Arrays[0].RelativePath.Should().Be("temperature");
        metadata.Arrays[0].Compressor.Should().Be("zlib");
        metadata.Arrays[0].DimensionNames.Should().Equal("y", "x");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_TemporalAttrsPresent_PopulatesTemporalExtent()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithTime(
            root: "stores/timeseries",
            timeSteps: 5,
            rows: 8,
            cols: 8,
            includeTemporalAttrs: true);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/timeseries");

        metadata.TemporalDimension.Should().Be("time");
        metadata.Temporal.Should().NotBeNull();
        metadata.Temporal!.Start.Should().Be(new System.DateTimeOffset(2026, 1, 1, 0, 0, 0, System.TimeSpan.Zero));
        metadata.Temporal.End.Should().Be(new System.DateTimeOffset(2026, 1, 5, 0, 0, 0, System.TimeSpan.Zero));
        metadata.Temporal.StepCount.Should().Be(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_TemporalAttrsAbsent_TemporalExtentNull()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithTime(
            root: "stores/timeseries-notime",
            timeSteps: 5,
            rows: 8,
            cols: 8,
            includeTemporalAttrs: false);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/timeseries-notime");

        metadata.TemporalDimension.Should().Be("time");
        metadata.Temporal.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_InvalidJson_ThrowsInvalidData()
    {
        var objects = ZarrFixtureBuilder.BuildInvalidJson("stores/broken");
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var act = () => extractor.ReadMetadataAsync(reader, "bucket", "stores/broken");

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3ArrayWithoutZarrJson_Rejected()
    {
        // A `.zarray` (v2 layout) that declares zarr_format:3 is malformed: real v3
        // stores carry metadata in zarr.json. The reader must reject it.
        var objects = ZarrFixtureBuilder.BuildUnsupportedV3("stores/v3-bad");
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var act = () => extractor.ReadMetadataAsync(reader, "bucket", "stores/v3-bad");

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*v3*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3SingleArray_DiscoversShapeAndNormalizesDtype()
    {
        var objects = ZarrFixtureBuilder.BuildV3SingleArray(
            root: "stores/v3-single",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 10 + c,
            gzip: false);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/v3-single");

        metadata.ZarrFormat.Should().Be(ZarrFormatVersion.V3);
        metadata.Arrays.Should().HaveCount(1);
        var array = metadata.Arrays[0];
        array.Name.Should().Be("v3-single");
        array.Shape.Should().Equal(8, 8);
        array.Chunks.Should().Equal(4, 4);
        array.DataType.Should().Be("<f4");
        array.Compressor.Should().BeNull();
        array.DimensionNames.Should().Equal("y", "x");
        array.ChunkKeyEncoding.Prefix.Should().Be("c");
        array.ChunkKeyEncoding.Separator.Should().Be("/");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"name\":\"gzip\",\"configuration\":{\"level\":5}}]")]
    [InlineData("[{\"name\":\"gzip\",\"configuration\":{\"level\":5}},{\"name\":\"bytes\",\"configuration\":{\"endian\":\"little\"}}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":\"little\"}},{\"name\":\"bytes\",\"configuration\":{\"endian\":\"little\"}}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":\"little\"}},{\"name\":\"gzip\",\"configuration\":{\"level\":5}},{\"name\":\"gzip\",\"configuration\":{\"level\":5}}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":\"invalid\"}}]")]
    [InlineData("[{\"name\":\"bytes\"}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":3}}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":\"big\"}}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":\"little\"}},{\"name\":\"gzip\",\"configuration\":{\"level\":10}}]")]
    [InlineData("[{\"name\":\"bytes\",\"configuration\":{\"endian\":\"little\"}},{\"name\":\"gzip\"}]")]
    public async Task ReadMetadataAsync_V3UnsupportedPipeline_RejectedBeforeChunkRead(string codecs)
    {
        var objects = ZarrFixtureBuilder.BuildV3SingleArray("stores/pipeline", 2, 2, 2, 2, (r, c) => r + c, gzip: true);
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(objects["stores/pipeline/zarr.json"])!;
        metadata["codecs"] = System.Text.Json.Nodes.JsonNode.Parse(codecs);
        objects["stores/pipeline/zarr.json"] = System.Text.Encoding.UTF8.GetBytes(metadata.ToJsonString());
        // Only metadata is available: unsupported pipelines must fail before any sample access.
        objects.Remove("stores/pipeline/c/0/0");
        var reader = new InMemoryZarrRangeReader(objects);
        var act = () => new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "stores/pipeline");

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3Group_PopulatesGeoreferencing()
    {
        var objects = ZarrFixtureBuilder.BuildV3Group(
            root: "stores/v3-group",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => r + c,
            srid: 4326,
            xMin: -180,
            yMin: -90,
            xMax: 180,
            yMax: 90);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/v3-group");

        metadata.ZarrFormat.Should().Be(ZarrFormatVersion.V3);
        metadata.Srid.Should().Be(4326);
        metadata.Extent.XMin.Should().Be(-180);
        metadata.Extent.YMax.Should().Be(90);
        metadata.PrimaryVariable.Should().Be("temperature");
        metadata.Arrays.Should().HaveCount(1);
        metadata.Arrays[0].RelativePath.Should().Be("temperature");
        metadata.Arrays[0].DimensionNames.Should().Equal("y", "x");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3UnsupportedCodec_Rejected()
    {
        var objects = ZarrFixtureBuilder.BuildV3UnsupportedCodec("stores/v3-blosc");
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var act = () => extractor.ReadMetadataAsync(reader, "bucket", "stores/v3-blosc");

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*blosc*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_FortranOrder_Rejected()
    {
        var objects = ZarrFixtureBuilder.BuildFortranOrder("stores/fortran");
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var act = () => extractor.ReadMetadataAsync(reader, "bucket", "stores/fortran");

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*Fortran*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_NonNullFilters_Rejected()
    {
        var objects = ZarrFixtureBuilder.BuildFilteredArray("stores/filtered");
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var act = () => extractor.ReadMetadataAsync(reader, "bucket", "stores/filtered");

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*filters*not supported*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_EvenlySpacedVerticalAxis_IsDiscovered()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithVerticalAxis(
            root: "stores/vertical", levels: 4, rows: 4, cols: 4, explicitCoordinates: false);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/vertical");

        metadata.Axes.Should().HaveCount(1);
        var axis = metadata.Axes[0];
        axis.Name.Should().Be("elevation");
        axis.Count.Should().Be(4);
        axis.Coordinates.Should().BeNull();
        axis.Start.Should().Be(0);
        axis.End.Should().Be(1000);
        axis.Unit.Should().Be("m");
        axis.Positive.Should().Be("up");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_ExplicitVerticalAxis_CarriesCoordinates()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithVerticalAxis(
            root: "stores/vertical-explicit", levels: 4, rows: 4, cols: 4, explicitCoordinates: true);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/vertical-explicit");

        metadata.Axes.Should().HaveCount(1);
        metadata.Axes[0].Coordinates.Should().Equal(0d, 10d, 100d, 1000d);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_NoAxesManifest_YieldsEmptyAxes()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "stores/noaxes", rows: 8, cols: 8, chunkRows: 4, chunkCols: 4,
            sample: (r, c) => r + c, srid: 4326, xMin: -180, yMin: -90, xMax: 180, yMax: 90);
        var reader = new InMemoryZarrRangeReader(objects);
        var extractor = new ZarrMetadataExtractor();

        var metadata = await extractor.ReadMetadataAsync(reader, "bucket", "stores/noaxes");

        metadata.Axes.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V2ConsolidatedMetadata_ParsesVariablesWithoutPerVariableReads()
    {
        const string root = "stores/v2-consolidated";
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [root + "/.zmetadata"] = Encoding.UTF8.GetBytes("""
            {
              "zarr_consolidated_format": 1,
              "metadata": {
                ".zgroup": { "zarr_format": 2 },
                ".zattrs": { "crs_wkid": 4326, "extent": [0, 0, 8, 8], "primary_variable": "temp", "x_dimension": "x", "y_dimension": "y", "variables": ["temp", "salinity"] },
                "temp/.zarray": { "zarr_format": 2, "shape": [8, 8], "chunks": [4, 4], "dtype": "<f4", "compressor": null, "fill_value": "NaN", "order": "C", "filters": null },
                "temp/.zattrs": { "_ARRAY_DIMENSIONS": ["y", "x"] },
                "salinity/.zarray": { "zarr_format": 2, "shape": [8, 8], "chunks": [4, 4], "dtype": "<f4", "compressor": null, "fill_value": 0, "order": "C", "filters": null },
                "salinity/.zattrs": { "_ARRAY_DIMENSIONS": ["y", "x"] }
              }
            }
            """)
        };
        var requestedKeys = new List<string>();
        var tracking = CreateTrackingRangeReader(new InMemoryZarrRangeReader(objects), requestedKeys);

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(tracking, "bucket", root);

        metadata.Arrays.Select(a => a.Name).Should().Equal("temp", "salinity");
        metadata.Arrays[0].DimensionNames.Should().Equal("y", "x");
        metadata.Srid.Should().Be(4326);
        requestedKeys.Should().NotContain(k =>
            k.Contains("/temp/", StringComparison.Ordinal) || k.Contains("/salinity/", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3ConsolidatedMetadata_ParsesVariablesWithoutPerVariableReads()
    {
        const string root = "stores/v3-consolidated";
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [root + "/zarr.json"] = Encoding.UTF8.GetBytes("""
            {
              "zarr_format": 3,
              "node_type": "group",
              "attributes": { "crs_wkid": 4326, "extent": [0, 0, 8, 8], "primary_variable": "temp", "variables": ["temp"] },
              "consolidated_metadata": {
                "kind": "inline",
                "must_understand": false,
                "metadata": {
                  "temp": {
                    "zarr_format": 3,
                    "node_type": "array",
                    "shape": [8, 8],
                    "data_type": "float32",
                    "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [4, 4] } },
                    "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } },
                    "fill_value": "NaN",
                    "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }],
                    "dimension_names": ["y", "x"]
                  }
                }
              }
            }
            """)
        };
        var requestedKeys = new List<string>();
        var tracking = CreateTrackingRangeReader(new InMemoryZarrRangeReader(objects), requestedKeys);

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(tracking, "bucket", root);

        metadata.ZarrFormat.Should().Be(ZarrFormatVersion.V3);
        metadata.Arrays.Should().ContainSingle().Which.Name.Should().Be("temp");
        requestedKeys.Should().NotContain(k => k.Contains("/temp/zarr.json", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("\"t_step_seconds\":1e400")]
    [InlineData("\"t_step\":1e400")]
    public async Task ReadMetadataAsync_InfiniteTimeStep_YieldsNoTemporalExtent(string step)
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithTime(
            root: "stores/step", timeSteps: 5, rows: 8, cols: 8, includeTemporalAttrs: true);

        var metadata = await ReadWithAttributeAsync(objects, "stores/step", ("\"t_step_seconds\":86400", step));

        metadata.TemporalDimension.Should().Be("time");
        metadata.Temporal.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("\"end\":1000", "\"end\":1e400")]
    [InlineData("\"start\":0", "\"start\":-1e400")]
    public async Task ReadMetadataAsync_InfiniteAxisBound_DropsTheAxis(string written, string damaged)
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithVerticalAxis(
            root: "stores/axis", levels: 4, rows: 4, cols: 4, explicitCoordinates: false);

        var metadata = await ReadWithAttributeAsync(objects, "stores/axis", (written, damaged));

        metadata.Axes.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_InfiniteAxisCoordinate_DropsTheAxis()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithVerticalAxis(
            root: "stores/axis", levels: 4, rows: 4, cols: 4, explicitCoordinates: true);

        var metadata = await ReadWithAttributeAsync(objects, "stores/axis", ("[0,10,100,1000]", "[0,10,100,1e400]"));

        metadata.Axes.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_InfiniteExtent_ThrowsInvalidData()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedWithTime(
            root: "stores/extent", timeSteps: 5, rows: 8, cols: 8, includeTemporalAttrs: true);

        var act = () => ReadWithAttributeAsync(objects, "stores/extent", ("[-180,-90,180,90]", "[-180,-90,1e400,90]"));

        await act.Should().ThrowAsync<System.IO.InvalidDataException>().WithMessage("*extent*finite*");
    }

    private static Task<ZarrStoreMetadata> ReadWithAttributeAsync(
        Dictionary<string, byte[]> objects,
        string root,
        (string Written, string Replacement) attribute)
    {
        var attributes = System.Text.Encoding.UTF8.GetString(objects[root + "/.zattrs"]);
        attributes.Should().Contain(attribute.Written);
        objects[root + "/.zattrs"] = System.Text.Encoding.UTF8.GetBytes(attributes.Replace(attribute.Written, attribute.Replacement));
        return new ZarrMetadataExtractor().ReadMetadataAsync(new InMemoryZarrRangeReader(objects), "bucket", root);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"crs":"EPSG:4326"}""", 4326)]
    [InlineData("""{"crs":"EPSG:4267"}""", 4267)]
    [InlineData("""{"crs":"GEOGCS[\"WGS 84\"]"}""", 4326)]
    public async Task ReadMetadataAsync_V2RootCrsWithoutExtent_RunsCfGeoreferencing(string rootAttrsJson, int expectedSrid)
    {
        const string root = "stores/cf-with-root-crs";
        var objects = BuildV2CfLatLonStore(root, rootAttrsJson);

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", root);

        metadata.Srid.Should().Be(expectedSrid);
        metadata.PrimaryVariable.Should().Be("temperature");
        metadata.SpatialXDimension.Should().Be("lon");
        metadata.SpatialYDimension.Should().Be("lat");
        metadata.Extent.XMin.Should().BeApproximately(-122.525, 1e-9);
        metadata.Extent.XMax.Should().BeApproximately(-122.325, 1e-9);
        metadata.Extent.YMin.Should().BeApproximately(37.675, 1e-9);
        metadata.Extent.YMax.Should().BeApproximately(37.875, 1e-9);
        metadata.Extent.Srid.Should().Be(expectedSrid);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V2RootProjectedCrsWithoutExtent_UsesRootSridWithCfCoordinates()
    {
        const string root = "stores/cf-with-root-utm";
        var objects = BuildV2CfProjectedStore(root, """{"crs":"EPSG:32610"}""");

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", root);

        metadata.Srid.Should().Be(32610);
        metadata.PrimaryVariable.Should().Be("elevation");
        metadata.SpatialXDimension.Should().Be("x");
        metadata.SpatialYDimension.Should().Be("y");
        metadata.Extent.XMin.Should().BeApproximately(500000, 1e-9);
        metadata.Extent.XMax.Should().BeApproximately(500400, 1e-9);
        metadata.Extent.YMin.Should().BeApproximately(4200000, 1e-9);
        metadata.Extent.YMax.Should().BeApproximately(4200400, 1e-9);
        metadata.Extent.Srid.Should().Be(32610);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V2RootCrsAndTimeWithoutExtent_PreservesRootTemporalMetadata()
    {
        const string root = "stores/cf-with-root-time";
        var rootAttrs = """{"crs":"EPSG:4326","t_dimension":"time","t_start":"2026-01-01T00:00:00Z","t_end":"2026-01-03T00:00:00Z","t_step_seconds":86400}""";
        var objects = BuildV2CfLatLonWithUntypedTimeStore(root, rootAttrs);

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", root);

        metadata.Srid.Should().Be(4326);
        metadata.Extent.XMin.Should().BeApproximately(-122.525, 1e-9);
        metadata.TemporalDimension.Should().Be("time");
        metadata.Temporal.Should().NotBeNull();
        metadata.Temporal!.Start.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        metadata.Temporal.End.Should().Be(new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero));
        metadata.Temporal.StepCount.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("EPSG:4326")]
    [InlineData("EPSG:32610")]
    public async Task ReadMetadataAsync_V2RootCrsWithoutExtentOrCfCoordinates_DoesNotPairSridWithPixelFallback(string crs)
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "stores/crs-only",
            rows: 8,
            cols: 12,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => r + c,
            srid: 4326,
            xMin: -180,
            yMin: -90,
            xMax: 180,
            yMax: 90);
        objects["stores/crs-only/.zattrs"] = Encoding.UTF8.GetBytes($$"""{"variables":["temperature"],"crs":"{{crs}}"}""");

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", "stores/crs-only");

        metadata.Srid.Should().Be(0);
        metadata.Extent.Srid.Should().Be(0);
    }

    private static byte[] EncodeFloat64(params double[] values)
        => values.SelectMany(BitConverter.GetBytes).ToArray();

    private static Dictionary<string, byte[]> BuildV2CfStore(string root, string rootAttrsJson, string consolidatedMetadataJson)
        => new(StringComparer.Ordinal)
        {
            [root + "/.zgroup"] = """{"zarr_format":2}"""u8.ToArray(),
            [root + "/.zattrs"] = Encoding.UTF8.GetBytes(rootAttrsJson),
            [root + "/.zmetadata"] = Encoding.UTF8.GetBytes(consolidatedMetadataJson),
        };

    private static Dictionary<string, byte[]> BuildV2CfLatLonStore(string root, string rootAttrsJson)
    {
        var objects = BuildV2CfStore(
            root,
            rootAttrsJson,
            """
            {
              "zarr_consolidated_format": 1,
              "metadata": {
                ".zgroup": { "zarr_format": 2 },
                "lat/.zarray": { "chunks": [4], "compressor": null, "dtype": "<f8", "fill_value": null, "filters": null, "order": "C", "shape": [4], "zarr_format": 2 },
                "lat/.zattrs": { "standard_name": "latitude", "units": "degrees_north", "_ARRAY_DIMENSIONS": ["lat"] },
                "lon/.zarray": { "chunks": [4], "compressor": null, "dtype": "<f8", "fill_value": null, "filters": null, "order": "C", "shape": [4], "zarr_format": 2 },
                "lon/.zattrs": { "standard_name": "longitude", "units": "degrees_east", "_ARRAY_DIMENSIONS": ["lon"] },
                "temperature/.zarray": { "chunks": [4, 4], "compressor": null, "dtype": "<f4", "fill_value": null, "filters": null, "order": "C", "shape": [4, 4], "zarr_format": 2 },
                "temperature/.zattrs": { "_ARRAY_DIMENSIONS": ["lat", "lon"] }
              }
            }
            """);
        objects[root + "/lat/0"] = EncodeFloat64(37.70, 37.75, 37.80, 37.85);
        objects[root + "/lon/0"] = EncodeFloat64(-122.50, -122.45, -122.40, -122.35);
        return objects;
    }

    private static Dictionary<string, byte[]> BuildV2CfProjectedStore(string root, string rootAttrsJson)
    {
        var objects = BuildV2CfStore(
            root,
            rootAttrsJson,
            """
            {
              "zarr_consolidated_format": 1,
              "metadata": {
                ".zgroup": { "zarr_format": 2 },
                "y/.zarray": { "chunks": [4], "compressor": null, "dtype": "<f8", "fill_value": null, "filters": null, "order": "C", "shape": [4], "zarr_format": 2 },
                "y/.zattrs": { "standard_name": "projection_y_coordinate", "units": "m", "_ARRAY_DIMENSIONS": ["y"] },
                "x/.zarray": { "chunks": [4], "compressor": null, "dtype": "<f8", "fill_value": null, "filters": null, "order": "C", "shape": [4], "zarr_format": 2 },
                "x/.zattrs": { "standard_name": "projection_x_coordinate", "units": "m", "_ARRAY_DIMENSIONS": ["x"] },
                "elevation/.zarray": { "chunks": [4, 4], "compressor": null, "dtype": "<f4", "fill_value": null, "filters": null, "order": "C", "shape": [4, 4], "zarr_format": 2 },
                "elevation/.zattrs": { "_ARRAY_DIMENSIONS": ["y", "x"] }
              }
            }
            """);
        objects[root + "/y/0"] = EncodeFloat64(4200050, 4200150, 4200250, 4200350);
        objects[root + "/x/0"] = EncodeFloat64(500050, 500150, 500250, 500350);
        return objects;
    }

    private static Dictionary<string, byte[]> BuildV2CfLatLonWithUntypedTimeStore(string root, string rootAttrsJson)
    {
        var objects = BuildV2CfStore(
            root,
            rootAttrsJson,
            """
            {
              "zarr_consolidated_format": 1,
              "metadata": {
                ".zgroup": { "zarr_format": 2 },
                "lat/.zarray": { "chunks": [4], "compressor": null, "dtype": "<f8", "fill_value": null, "filters": null, "order": "C", "shape": [4], "zarr_format": 2 },
                "lat/.zattrs": { "standard_name": "latitude", "units": "degrees_north", "_ARRAY_DIMENSIONS": ["lat"] },
                "lon/.zarray": { "chunks": [4], "compressor": null, "dtype": "<f8", "fill_value": null, "filters": null, "order": "C", "shape": [4], "zarr_format": 2 },
                "lon/.zattrs": { "standard_name": "longitude", "units": "degrees_east", "_ARRAY_DIMENSIONS": ["lon"] },
                "temperature/.zarray": { "chunks": [3, 4, 4], "compressor": null, "dtype": "<f4", "fill_value": null, "filters": null, "order": "C", "shape": [3, 4, 4], "zarr_format": 2 },
                "temperature/.zattrs": { "_ARRAY_DIMENSIONS": ["time", "lat", "lon"] }
              }
            }
            """);
        objects[root + "/lat/0"] = EncodeFloat64(37.70, 37.75, 37.80, 37.85);
        objects[root + "/lon/0"] = EncodeFloat64(-122.50, -122.45, -122.40, -122.35);
        return objects;
    }

    private static ICloudRangeReader CreateTrackingRangeReader(InMemoryZarrRangeReader inner, List<string> requestedKeys)
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(inner.Provider);
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedKeys.Add(call.ArgAt<string>(1));
                return inner.ReadRangeAsync(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<long>(2), call.ArgAt<int>(3), call.ArgAt<CancellationToken>(4));
            });
        reader.GetObjectSizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedKeys.Add(call.ArgAt<string>(1));
                return inner.GetObjectSizeAsync(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<CancellationToken>(2));
            });
        return reader;
    }
}
