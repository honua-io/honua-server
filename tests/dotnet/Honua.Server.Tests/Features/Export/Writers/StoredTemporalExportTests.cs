// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.Plugins.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Export.Writers;

[Protocol(TestProtocols.TestQuality)]
public sealed class StoredTemporalExportTests
{
    private const long InspectedOnEpochMilliseconds = 1_733_097_600_000;
    private static readonly DateTime InspectedOn = new(2024, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    public static TheoryData<object> StoredInspectionDates => new()
    {
        InspectedOnEpochMilliseconds,
        (double)InspectedOnEpochMilliseconds,
        "2024-12-02T00:00:00Z"
    };

    [UnitTheory]
    [MemberData(nameof(StoredInspectionDates))]
    [Operation(Operations.Export)]
    public async Task ShapefileExport_StoredDateForms_WritesTheDate(object stored)
    {
        var fields = new[]
        {
            new ExportField("inspected", ExportFieldType.DateTime, true),
            new ExportField("due", ExportFieldType.Date, true)
        };

        var archive = await ShapefileArchive.WriteAsync(fields, Row(1, ("inspected", stored), ("due", stored)));

        var row = archive.Rows.Should().ContainSingle().Subject;
        row["inspected"].Should().Be(InspectedOn);
        row["due"].Should().Be(InspectedOn);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task CsvExport_StoredDateForms_WritesOneConsistentRepresentation()
    {
        var fields = new[]
        {
            new ExportField("inspected", ExportFieldType.DateTime, true),
            new ExportField("due", ExportFieldType.Date, true)
        };
        object[] stored = [InspectedOnEpochMilliseconds, (double)InspectedOnEpochMilliseconds, "2024-12-02T00:00:00Z"];
        var rows = stored.Select((value, index) => Row(index + 1, ("inspected", value), ("due", value))).ToArray();

        await using var output = new MemoryStream();
        await CsvExportWriter.WriteAsync(output, ToAsyncEnumerable(rows), fields, CancellationToken.None);

        var lines = Encoding.UTF8.GetString(output.ToArray()).TrimStart('﻿')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Skip(1).Select(line => string.Join(',', line.Split(',').Take(2)))
            .Should().AllBe("2024-12-02T00:00:00.0000000Z,2024-12-02");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task CsvOutputFormat_FieldsTypedAsTheEndpointBuildsThem_WritesIsoDates()
    {
        var context = new FeatureOutputFormatContext(
            "parcels",
            0,
            "inspections",
            [
                new FeatureOutputField("inspected", nameof(ExportFieldType.DateTime), true),
                new FeatureOutputField("due", nameof(ExportFieldType.Date), true)
            ],
            4326);
        object[] stored = [InspectedOnEpochMilliseconds, "2024-12-02T00:00:00Z"];
        var rows = stored.Select((value, index) => Row(index + 1, ("inspected", value), ("due", value))).ToArray();

        await using var output = new MemoryStream();
        await CsvOutputFormat.Instance.WriteAsync(ToAsyncEnumerable(rows), context, output, CancellationToken.None);

        var csv = Encoding.UTF8.GetString(output.ToArray());
        csv.Should().NotMatchRegex(@"\d{13}");
        csv.TrimStart('\uFEFF').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1).Select(line => string.Join(',', line.Split(',').Take(2)))
            .Should().AllBe("2024-12-02T00:00:00.0000000Z,2024-12-02");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ShapefileExport_TextOverDbfLimit_TruncatesOnCharacterBoundaryAndWarns()
    {
        var fields = new[]
        {
            new ExportField("notes", ExportFieldType.String, true),
            new ExportField("place", ExportFieldType.String, true)
        };
        var archive = await ShapefileArchive.WriteAsync(
            fields,
            Row(1, ("notes", new string('a', 300)), ("place", new string('é', 200))),
            Row(2, ("notes", "short"), ("place", "Hilo")));

        archive.Rows[0]["notes"].Should().Be(new string('a', 254));
        archive.Rows[0]["place"].Should().Be(new string('é', 127),
            "a two-byte character must never be split at the 254-byte DBF limit");
        archive.Warnings.Should().Contain(warning => warning.Contains("'notes'") && warning.Contains("1 row"));
        archive.Warnings.Should().Contain(warning => warning.Contains("'place'") && warning.Contains("1 row"));
        archive.ResultWarnings.Should().BeEquivalentTo(archive.Warnings);
        archive.CodePage.Should().Be("UTF-8");
    }

    [UnitTheory]
    [InlineData(nameof(ExportFieldType.DateTime))]
    [InlineData(nameof(ExportFieldType.Date))]
    [Operation(Operations.Export)]
    public async Task ShapefileExport_TimestampWithTimeOfDay_WarnsThatTheTimeWasDropped(string fieldType)
    {
        var fields = new[] { new ExportField("seen", Enum.Parse<ExportFieldType>(fieldType), true) };
        var archive = await ShapefileArchive.WriteAsync(
            fields,
            Row(1, ("seen", "2026-11-03T14:25:00Z")),
            Row(2, ("seen", "2026-11-04T00:00:00Z")),
            Row(3, ("seen", 1_762_179_900_000L)));

        archive.Rows.Select(row => row["seen"]).Should().Equal(
            new DateTime(2026, 11, 3), new DateTime(2026, 11, 4), new DateTime(2025, 11, 3));
        archive.Warnings.Should().ContainSingle(warning =>
            warning.Contains("'seen'") && warning.Contains("2 rows") && warning.Contains("time of day"));
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Exports_EpochOutsideTheCalendarRange_KeepTheRowInsteadOfFailing()
    {
        var fields = new[] { new ExportField("seen", ExportFieldType.DateTime, true) };
        var outOfRange = Row(1, ("seen", long.MaxValue));

        var archive = await ShapefileArchive.WriteAsync(fields, outOfRange);
        await using var csv = new MemoryStream();
        await CsvExportWriter.WriteAsync(csv, ToAsyncEnumerable(outOfRange), fields, CancellationToken.None);

        archive.Rows.Should().ContainSingle().Which["seen"].Should().BeNull();
        Encoding.UTF8.GetString(csv.ToArray()).Should().Contain(long.MaxValue.ToString(CultureInfo.InvariantCulture));
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ShapefileExport_NothingLost_WritesNoWarningsFile()
    {
        var fields = new[] { new ExportField("seen", ExportFieldType.DateTime, true) };

        var archive = await ShapefileArchive.WriteAsync(fields, Row(1, ("seen", "2026-11-04T00:00:00Z")));

        archive.Warnings.Should().BeEmpty();
        archive.ResultWarnings.Should().BeEmpty();
    }

    private static Feature Row(long id, params (string Name, object Value)[] attributes)
    {
        var geometry = new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(-155.08, 19.72)));
        return Feature.Create(id, geometry, attributes.ToImmutableDictionary(a => a.Name, a => (object?)a.Value));
    }

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(params Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }

    private sealed record ShapefileArchive
    {
        public required List<IReadOnlyDictionary<string, object?>> Rows { get; init; }
        public required string[] Warnings { get; init; }
        public required IReadOnlyList<string> ResultWarnings { get; init; }
        public required string? CodePage { get; init; }

        public static async Task<ShapefileArchive> WriteAsync(ExportField[] fields, params Feature[] features)
        {
            await using var output = new MemoryStream();
            var result = await ShapefileExportWriter.WriteAsync(
                output, ToAsyncEnumerable(features), fields, ExportGeometryType.Point, prjWkt: null,
                NullLogger.Instance, CancellationToken.None);

            var directory = Path.Join(Path.GetTempPath(), "honua-shp-test", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                output.Position = 0;
                using (var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
                {
                    zip.ExtractToDirectory(directory);
                }

                return new ShapefileArchive
                {
                    Rows = ReadRows(Directory.GetFiles(directory, "*.shp").Single()),
                    Warnings = ReadLinesIfPresent(Path.Join(directory, "export-warnings.txt")),
                    ResultWarnings = result.Warnings,
                    CodePage = Directory.GetFiles(directory, "*.cpg").Select(File.ReadAllText).SingleOrDefault()
                };
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static List<IReadOnlyDictionary<string, object?>> ReadRows(string shpPath)
        {
            using var reader = Shapefile.OpenRead(shpPath, new ShapefileReaderOptions { Encoding = Encoding.UTF8 });
            var rows = new List<IReadOnlyDictionary<string, object?>>();
            while (reader.Read(out _, out var feature))
            {
                rows.Add(feature!.Attributes.GetNames()
                    .ToDictionary(name => name, name => (object?)feature.Attributes[name]));
            }

            return rows;
        }

        private static string[] ReadLinesIfPresent(string path)
            => File.Exists(path) ? File.ReadAllLines(path) : [];
    }
}
