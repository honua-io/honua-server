// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class CsvExportFidelityTests
{
    [Fact]
    public async Task WriteAsync_ProjectedGeometry_EmitsBareWktCarryingNoSrid()
    {
        // A Web Mercator point: the ordinates alone cannot imply the CRS, which is exactly why the
        // missing SRID matters. 4326 and 3857 coordinates are not distinguishable by inspection
        // once the magnitudes overlap, and a consumer that assumes degrees puts this in the Gulf
        // of Guinea.
        var factory = new GeometryFactory(new PrecisionModel(), 3857);
        var point = factory.CreatePoint(new Coordinate(-13629378.29, 4544069.28));

        var csv = await ExportAsync(
            [Row(point, ImmutableDictionary<string, object?>.Empty.Add("name", "mercator"))],
            [new ExportField("name", ExportFieldType.String, true)]);

        csv.Should().StartWith(
            "\uFEFF",
            "the writer emits a UTF-8 BOM, which spreadsheet clients rely on and stricter parsers " +
            "must be told about — nothing asserted it before");

        var lines = csv.TrimStart('\uFEFF').Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().Be("name,WKT");
        lines[1].Should().Be(
            "mercator,POINT (-13629378.29 4544069.28)",
            "the geometry cell is bare WKT — no SRID= prefix, no CRS column, and no sidecar file. " +
            "A point's WKT contains no comma, so it is not quoted either");

        csv.Should().NotContain("SRID", "recording the loss: the exported CSV carries no CRS at all");
        csv.Should().NotContain("3857");
    }

    [Fact]
    public async Task WriteAsync_GeometryWktContainingCommas_IsQuoted()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var line = factory.CreateLineString([new Coordinate(-1, -2), new Coordinate(3, 4)]);

        var csv = await ExportAsync(
            [Row(line, ImmutableDictionary<string, object?>.Empty.Add("name", "route"))],
            [new ExportField("name", ExportFieldType.String, true)]);

        csv.TrimStart('\uFEFF').Split('\n', StringSplitOptions.RemoveEmptyEntries)[1].Should().Be(
            "route,\"LINESTRING (-1 -2, 3 4)\"",
            "a WKT containing a comma must be quoted so the row keeps two columns");
    }

    [Fact]
    public async Task WriteAsync_ThenRead_LosesTheSpatialReferenceButNotTheOrdinates()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 3857);
        var point = factory.CreatePoint(new Coordinate(-13629378.29, 4544069.28));

        var csv = await ExportAsync(
            [Row(point, ImmutableDictionary<string, object?>.Empty.Add("name", "mercator"))],
            [new ExportField("name", ExportFieldType.String, true)]);

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv.TrimStart('\uFEFF')));
        var readBack = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in Honua.Core.Features.FileImport.Services.CsvFormatReader
                           .ReadStreamingAsync(stream, CancellationToken.None))
        {
            readBack.Add(feature);
        }

        var geometry = readBack.Should().ContainSingle().Subject.Geometry;
        geometry.Coordinate.X.Should().Be(-13629378.29);
        geometry.Coordinate.Y.Should().Be(4544069.28);
        geometry.SRID.Should().NotBe(
            3857,
            "the export carried no SRID, so the reader cannot recover the source CRS — the caller " +
            "must supply it out of band (SourceSrid on import)");
    }

    [Fact]
    public async Task WriteAsync_TypedValues_AreFormattedWithInvariantCulture()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("when", new DateTime(2026, 1, 15, 8, 30, 45, DateTimeKind.Utc))
            .Add("offset", new DateTimeOffset(2026, 1, 15, 8, 30, 45, TimeSpan.FromHours(-8)))
            .Add("ratio", -1234.5678d)
            .Add("small", 1.5f)
            .Add("money", 1234.56m)
            .Add("flag", false)
            .Add("missing", null);

        var csv = await ExportAsync(
            [Row(factory.CreatePoint(new Coordinate(1, 2)), attributes)],
            [
                new ExportField("when", ExportFieldType.DateTime, true),
                new ExportField("offset", ExportFieldType.DateTime, true),
                new ExportField("ratio", ExportFieldType.Double, true),
                new ExportField("small", ExportFieldType.Float, true),
                new ExportField("money", ExportFieldType.Double, true),
                new ExportField("flag", ExportFieldType.Boolean, true),
                new ExportField("missing", ExportFieldType.String, true)
            ]);

        var row = csv.TrimStart('\uFEFF').Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];
        var cells = SplitCsvRow(row);

        cells[0].Should().Be("2026-01-15T08:30:45.0000000Z", "DateTime uses the round-trip \"O\" format");
        cells[1].Should().Be("2026-01-15T08:30:45.0000000-08:00", "the offset must survive");
        cells[2].Should().Be(
            (-1234.5678d).ToString("G", CultureInfo.InvariantCulture),
            "numbers are formatted with the invariant culture, never the ambient one");
        cells[3].Should().Be("1.5");
        cells[4].Should().Be("1234.56");
        cells[5].Should().Be("false", "booleans are lower-case literals, not True/False");
        cells[6].Should().BeEmpty("a null attribute is an empty cell, not the text \"null\"");
    }

    [UnitTest]
    public async Task WriteAsync_FormulaInjectionStrings_AreNeutralizedWhileSignedNumbersRemainUnchanged()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("eq", "=SUM(A1:A2)")
            .Add("plus", "+cmd|' /C calc'!A0")
            .Add("minus", "-1+1")
            .Add("at", "@SUM(1+1)")
            .Add("tab_eq", "\t=cmd")
            .Add("signed_neg", "-42.5")
            .Add("signed_pos", "+3.14");

        var csv = await ExportAsync(
            [Row(factory.CreatePoint(new Coordinate(1, 2)), attributes)],
            [
                new ExportField("eq", ExportFieldType.String, true),
                new ExportField("plus", ExportFieldType.String, true),
                new ExportField("minus", ExportFieldType.String, true),
                new ExportField("at", ExportFieldType.String, true),
                new ExportField("tab_eq", ExportFieldType.String, true),
                new ExportField("signed_neg", ExportFieldType.String, true),
                new ExportField("signed_pos", ExportFieldType.String, true)
            ]);

        var row = csv.TrimStart('\uFEFF').Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];
        var cells = SplitCsvRow(row);

        cells[0].Should().Be("'=SUM(A1:A2)");
        cells[1].Should().Be("'+cmd|' /C calc'!A0");
        cells[2].Should().Be("'-1+1");
        cells[3].Should().Be("'@SUM(1+1)");
        cells[4].Should().Be("'\t=cmd");
        cells[5].Should().Be("-42.5");
        cells[6].Should().Be("+3.14");
    }

    private static Feature Row(Geometry geometry, ImmutableDictionary<string, object?> attributes)
        => Feature.Create(1, new WKBWriter(ByteOrder.LittleEndian, false, true, true).Write(geometry), attributes);

    private static async Task<string> ExportAsync(Feature[] rows, ExportField[] fields)
    {
        await using var output = new MemoryStream();
        (await CsvExportWriter.WriteAsync(output, ToAsyncEnumerable(rows), fields, CancellationToken.None))
            .Should().Be(rows.Length);
        return Encoding.UTF8.GetString(output.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(Feature[] rows)
    {
        foreach (var row in rows)
        {
            yield return row;
        }

        await Task.CompletedTask;
    }

    private static string[] SplitCsvRow(string row)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var character in row)
        {
            if (character == '"')
            {
                quoted = !quoted;
            }
            else if (character == ',' && !quoted)
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        cells.Add(current.ToString());
        return [.. cells];
    }
}
