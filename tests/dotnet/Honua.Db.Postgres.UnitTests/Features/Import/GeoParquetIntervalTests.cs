// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;
using Parquet;
using Parquet.File.Values.Primitives;
using Parquet.Schema;
using ParquetDataColumn = Parquet.Data.DataColumn;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Xunit.Trait("Tier", "Fast")]
public sealed class GeoParquetIntervalTests
{
    [UnitTheory]
    [InlineData(new[] { 14, 3, 4_005 }, "P14M3DT4.005S")]
    [InlineData(new[] { 0, 0, 0 }, "PT0S")]
    [InlineData(new[] { 1, 0, 0 }, "P1M")]
    [InlineData(new[] { 0, 0, 90_000 }, "PT90S")]
    public async Task ReadStreamingAsync_IntervalColumn_ReadsAnIsoDuration(int[] monthsDaysMilliseconds, string expected)
    {
        await using var stream = await CreateFileAsync(new Interval(monthsDaysMilliseconds[0], monthsDaysMilliseconds[1], monthsDaysMilliseconds[2]));
        var values = new List<object?>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
        {
            values.Add(feature.Attributes["duration"]);
        }

        values.Should().Equal(expected);
    }

    private static async Task<MemoryStream> CreateFileAsync(Interval interval)
    {
        var geometry = new DataField<byte[]>("geometry", true);
        var duration = new DataField<Interval>("duration");
        var stream = new MemoryStream();
        await using (var writer = await ParquetWriter.CreateAsync(new ParquetSchema(geometry, duration), stream))
        {
            writer.CustomMetadata = new Dictionary<string, string>
            {
                ["geo"] = """{"version":"1.1.0","primary_column":"geometry","columns":{"geometry":{"encoding":"WKB","geometry_types":["Point"]}}}""",
            };
            using var rowGroup = writer.CreateRowGroup();
            var point = new WKBWriter().Write(new NetTopologySuite.Geometries.Point(1, 2));
            await rowGroup.WriteColumnAsync(new ParquetDataColumn(geometry, new[] { point }));
            await rowGroup.WriteColumnAsync(new ParquetDataColumn(duration, new[] { interval }));
        }

        stream.Position = 0;
        return stream;
    }
}
