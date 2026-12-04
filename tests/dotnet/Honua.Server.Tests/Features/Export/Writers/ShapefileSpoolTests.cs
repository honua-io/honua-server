// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;
using WkbWriter = NetTopologySuite.IO.WKBWriter;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class ShapefileSpoolTests
{
    private static readonly GeometryFactory Factory = new(new PrecisionModel(), 4326);

    [UnitTest]
    public async Task WriteAsync_TruncatedFieldNameEndingInSpace_KeepsTheValue()
    {
        var feature = PointFeature(1, new Coordinate(1, 2), "route map details");

        var exported = await ExportAsync([new ExportField("route map details", ExportFieldType.String, true)], feature);

        exported.Should().ContainSingle().Which.Attributes["route map"].Should().Be("value 1");
    }

    [UnitTest]
    public async Task WriteAsync_LaterRowCarriesZ_WritesEveryRowWithZ()
    {
        var flat = PointFeature(1, new Coordinate(1, 2), "name");
        var raised = PointFeature(2, new CoordinateZ(3, 4, 5), "name");

        var exported = await ExportAsync([new ExportField("name", ExportFieldType.String, true)], flat, raised);

        exported.Select(row => row.Geometry.Coordinate.Z).Should().Equal(0, 5);
    }

    private static Feature PointFeature(long id, Coordinate coordinate, string fieldName)
        => Feature.Create(
            id,
            new WkbWriter { HandleOrdinates = Ordinates.XYZ }.Write(Factory.CreatePoint(coordinate)),
            ImmutableDictionary<string, object?>.Empty.Add(fieldName, $"value {id}"));

    private static async Task<List<IFeature>> ExportAsync(ExportField[] fields, params Feature[] features)
    {
        await using var output = new MemoryStream();
        await ShapefileExportWriter.WriteAsync(
            output, ToAsyncEnumerable(features), fields, ExportGeometryType.Point, prjWkt: null, NullLogger.Instance, CancellationToken.None);

        output.Position = 0;
        var extractedDir = Path.Join(Path.GetTempPath(), "honua-shp-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractedDir);
        try
        {
            using (var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
            {
                zip.ExtractToDirectory(extractedDir);
            }

            var shpPath = Directory.GetFiles(extractedDir, "*.shp").Single();
            return Shapefile.ReadAllFeatures(shpPath, new ShapefileReaderOptions { Encoding = Encoding.UTF8 }).ToList<IFeature>();
        }
        finally
        {
            Directory.Delete(extractedDir, recursive: true);
        }
    }

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }
}
