// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class RasterExecutionProofTests
{
    [IntegrationTheory]
    [InlineData("raster.reproject", "targetSrid")]
    [InlineData("gdal.gdalwarp", "targetSrs")]
    public async Task Reproject_NoDataTagOutsideTheByteRange_KeepsValidZeros(string processId, string targetInput)
    {
        var raster = new SquareRaster("Byte", -9999, [0, 2, 0, 4, 5, 0, 7, 8, 9, 10, 0, 12, 13, 14, 15, 0]);

        await AssertReprojectionKeepsEveryValue(raster, processId, targetInput);
    }

    [IntegrationTest]
    public async Task Reproject_NoDataTagAboveTheUInt16Range_KeepsValidMaximumValues()
    {
        const double maximum = ushort.MaxValue;
        var raster = new SquareRaster(
            "UInt16", 70000, [maximum, 2, maximum, 4, 5, maximum, 7, 8, 9, 10, maximum, 12, 13, 14, 15, maximum]);

        await AssertReprojectionKeepsEveryValue(raster, "raster.reproject", "targetSrid");
    }

    private async Task AssertReprojectionKeepsEveryValue(SquareRaster raster, string processId, string targetInput)
    {
        var source = await CreateRaster(raster);

        var output = await ExecuteRaster(processId, ("source", source), (targetInput, "3857"), ("resampling", "nearest"));

        var band = output.GetProperty("bands")[0];
        band.GetProperty("mask").EnumerateArray().Select(value => value.GetInt32()).Should().OnlyContain(value => value == 255);
        band.GetProperty("values").EnumerateArray().Select(value => value.GetDouble())
            .Should().Equal(raster.Values);
    }

    [IntegrationTest]
    public async Task Clip_NoDataTagOutsideTheByteRange_KeepsValidZeros()
    {
        var source = await CreateRaster(new("Byte", -9999, [0, 2, 3, 0]));
        var boundary = new NetTopologySuite.Geometries.GeometryFactory().ToGeometry(new NetTopologySuite.Geometries.Envelope(0, 2, 0, 2));

        var output = await ExecuteRaster("raster.clip", ("source", source),
            ("boundary", Convert.ToBase64String(boundary.AsBinary())), ("boundarySrid", "4326"));

        var band = output.GetProperty("bands")[0];
        band.GetProperty("mask").EnumerateArray().Select(value => value.GetInt32()).Should().OnlyContain(value => value == 255);
        band.GetProperty("values").EnumerateArray().Select(value => value.GetDouble()).Should().Equal(0, 2, 3, 0);
    }

    [IntegrationTest]
    public async Task Reclassify_NoDataTagOutsideTheByteRange_KeepsClass255Valid()
    {
        var output = await ExecuteRaster("raster.reclassify",
            ("source", await CreateRaster(new("Byte", -9999, [50, 2, 3, 50]))), ("remap", "50:255"));

        AssertBand(output, 0, [255, 2, 3, 255], "Byte", nodata: null, mask: [255, 255, 255, 255]);
    }

    [IntegrationTest]
    public async Task Reclassify_NaNNoDataToInt32_MasksTheHoleWithTheDeclaredNoData()
    {
        var output = await ExecuteRaster("raster.reclassify",
            ("source", await CreateRaster(new("Float32", double.NaN, [double.NaN, 5, 50, 60]))),
            ("remap", "0..10:1"), ("dataType", "Int32"));

        AssertBand(output, 0, [-int.MaxValue, 1, 50, 60], "Int32", -int.MaxValue);
    }

    [IntegrationTheory]
    [InlineData("where(A>100,1,0)", "Byte", 255)]
    [InlineData("A>100", "Byte", 255)]
    [InlineData("where(A>100,1,0)", "Int32", -int.MaxValue)]
    public async Task MapAlgebra_ComparisonOverNaNNoData_KeepsTheHoleAsNoData(string expression, string dataType, double noData)
    {
        var output = await ExecuteRaster("raster.map-algebra",
            ("sources", await CreateRaster(new("Float32", double.NaN, [double.NaN, 5, 150, 60]))),
            ("expression", expression), ("dataType", dataType));

        AssertBand(output, 0, [noData, 0, 1, 0], dataType, noData);
    }

    [IntegrationTest]
    public async Task MapAlgebra_NaNNoDataInTheSecondSourceOnly_MasksTheUnionOfBothHoles()
    {
        var first = await CreateRaster(new("Float32", NoData, [NoData, 5, 150, 60]));
        var second = await CreateRaster(new("Float32", double.NaN, [1, double.NaN, 1, 1]));

        var output = await ExecuteRaster("raster.map-algebra",
            ("sources", first + "|" + second), ("expression", "where((A>100)&(B>0),1,0)"), ("dataType", "Int16"));

        AssertBand(output, 0, [NoData, NoData, 1, 0], "Int16");
    }

    private sealed record SquareRaster(string BandType, double NoData, double[] Values);

    private async Task<string> CreateRaster(SquareRaster raster)
    {
        var (bandType, noData, values) = raster;
        var width = (int)Math.Sqrt(values.Length);
        Directory.CreateDirectory(_scratch);
        await Run("python3", ["-c", $$"""
            import json, math
            import numpy
            from osgeo import gdal, osr
            values = [math.nan if v is None else v for v in json.loads('{{JsonSerializer.Serialize(values.Select(v => double.IsNaN(v) ? (double?)null : v))}}')]
            nodata = json.loads('{{(double.IsNaN(noData) ? "null" : JsonSerializer.Serialize(noData))}}')
            dataset = gdal.GetDriverByName('GTiff').Create('created.tif', {{width}}, {{width}}, 1, gdal.GetDataTypeByName('{{bandType}}'))
            crs = osr.SpatialReference()
            crs.ImportFromEPSG(4326)
            dataset.SetProjection(crs.ExportToWkt())
            dataset.SetGeoTransform([0, 1, 0, {{width}}, 0, -1])
            band = dataset.GetRasterBand(1)
            band.SetNoDataValue(math.nan if nodata is None else nodata)
            band.WriteArray(numpy.array(values, dtype=float).reshape(-1, {{width}}))
            dataset = None
            """]);
        return Convert.ToBase64String(await File.ReadAllBytesAsync(Path.Join(_scratch, "created.tif")));
    }
}
