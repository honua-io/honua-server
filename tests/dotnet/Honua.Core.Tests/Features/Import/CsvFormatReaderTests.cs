// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class CsvFormatReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PostgisEwktExport_ImportsWithGeometry()
    {
        // A standard PostGIS CSV export encodes geometry as EWKT (SRID=<n>;WKT).
        var csv = """
            id,name,geom
            1,San Francisco,SRID=4326;POINT(-122.4194 37.7749)
            """;

        var (features, _) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-122.4194, 1e-6);
        point.SRID.Should().Be(4326);
        features[0].Attributes["name"].Should().Be("San Francisco");
        // The geometry column must be excluded from attributes on success.
        features[0].Attributes.Exists("geom").Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("POINT_X,POINT_Y")]
    [InlineData("X_COORD,Y_COORD")]
    [InlineData("LON_DD,LAT_DD")]
    public async Task ReadStreamingAsync_CommonCoordinateHeaders_MapsPoints(string coordinateHeaders)
    {
        var (features, _) = await ReadAllAsync($"name,{coordinateHeaders}\nHonolulu,-157.8,21.3\n");

        var point = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Subject;
        (point.X, point.Y).Should().Be((-157.8, 21.3));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_EwktProjectedSrid_KeepsEmbeddedSrid()
    {
        // The per-value SRID is part of the geometry. Callers must not replace it
        // with the 4326 factory default.
        var csv = """
            id,geom
            1,SRID=3857;POINT(-13627361 4544761)
            """;

        var (features, _) = await ReadAllAsync(csv);

        var point = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Subject;
        point.SRID.Should().Be(3857);
        point.X.Should().BeApproximately(-13627361, 0.5);
        point.Y.Should().BeApproximately(4544761, 0.5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryDetectGeometrySridAsync_EwkbHex_ReturnsEmbeddedSrid()
    {
        var writer = new WKBWriter { Strict = false, HandleSRID = true };
        var hex = Convert.ToHexString(writer.Write(new Point(-13627361, 4544761) { SRID = 3857 }));
        var csv = $"""
            id,geom
            1,{hex}
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var srid = await CsvFormatReader.TryDetectGeometrySridAsync(stream, CancellationToken.None);

        srid.Should().Be(3857);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryDetectGeometrySridAsync_PlainWkt_ReturnsNull()
    {
        var csv = """
            id,geom
            1,POINT(-122.4194 37.7749)
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var srid = await CsvFormatReader.TryDetectGeometrySridAsync(stream, CancellationToken.None);

        srid.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PostgisEwkbHexExport_ImportsWithGeometry()
    {
        // PostGIS also exports geometry as WKB/EWKB hex. This must parse too.
        var writer = new WKBWriter { Strict = false, HandleSRID = true };
        var hex = Convert.ToHexString(writer.Write(new Point(-122.4194, 37.7749) { SRID = 4326 }));
        var csv = $"""
            id,name,geom
            1,San Francisco,{hex}
            """;

        var (features, _) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-122.4194, 1e-6);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnparseableGeometry_WarnsAndPreservesRawValueInsteadOfSilentNull()
    {
        // A claimed geometry value that cannot be parsed must NOT silently import as a
        // successful null-geometry row with the raw value discarded. It is recorded on the
        // diagnostics sink (surfaced as an import warning) and the raw value is preserved.
        var csv = """
            id,name,wkt
            1,Broken,not-a-geometry
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        diagnostics.UnparseableGeometryRows.Should().Be(1);
        features.Should().ContainSingle();
        features[0].Geometry.Should().BeNull();
        features[0].Attributes["wkt"].Should().Be("not-a-geometry");
        features[0].Attributes["name"].Should().Be("Broken");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ValidWkt_DoesNotReportUnparseableGeometry()
    {
        var csv = """
            id,name,wkt
            1,Test,POINT(1 2)
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<Point>();
        diagnostics.UnparseableGeometryRows.Should().Be(0);
    }

    // -------------------------------------------------------------------
    // CsvImportOptions (explicit columns + address geocoding) — the MCP
    // honua_ingest_dataset options ride through these on the shared pipeline.
    // -------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_StrayQuoteInUnquotedField_DoesNotMergeFollowingRows()
    {
        // An inch mark is not a quoted-field opener. Three physical rows stay three features.
        var csv = """
            id,part,code
            1,12" pipe,a
            2,coupling,b
            3,12" valve,c
            """;

        var (features, _) = await ReadAllAsync(csv);

        features.Should().HaveCount(3);
        features[0].Attributes["part"].Should().Be("12\" pipe");
        features[0].Attributes["code"].Should().Be("a");
        features[1].Attributes["id"].Should().Be("2");
        features[1].Attributes["part"].Should().Be("coupling");
        features[2].Attributes["part"].Should().Be("12\" valve");
        features[2].Attributes["code"].Should().Be("c");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_QuotedFieldWithCommaAndEscapedQuote_StaysOneField()
    {
        var csv = """
            name,address
            Capitol,"1100 Congress Ave, ""Austin"", TX"
            """;

        var (features, _) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        features[0].Attributes["address"].Should().Be("1100 Congress Ave, \"Austin\", TX");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_QuotedFieldSpanningLines_JoinsUntilClosingQuote()
    {
        var csv = "id,note\n1,\"line1\nline2\",tail\n";

        var (features, _) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        features[0].Attributes["note"].Should().Be("line1\nline2");
        features[0].Attributes["id"].Should().Be("1");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_OpenQuoteWithManyContinuationLines_FinishesWithinOneSecond()
    {
        // An unclosed quote must not rescan the whole record on every continuation line.
        const int continuationLines = 200_000;
        var csv = new StringBuilder(continuationLines * 2 + 8);
        csv.Append('"');
        csv.Append('\n');
        for (var i = 0; i < continuationLines; i++)
        {
            csv.Append('a');
            csv.Append('\n');
        }

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv.ToString()));
        var started = System.Diagnostics.Stopwatch.StartNew();

        var act = async () =>
        {
            await foreach (var _ in CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
            {
                // Drain the reader. The assertion is that the unclosed quote throws, not that a row is yielded.
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>();
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_SingleCoordinateHeader_KeepsColumnAsAttribute()
    {
        // One coordinate-like header is not half of a point, so its values must
        // survive as an attribute beside a real geometry column.
        var csv = """
            id,x,wkt
            1,42,POINT(1 2)
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        features[0].Attributes["x"].Should().Be("42");
        features[0].Attributes["id"].Should().Be("1");
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(1, 1e-6);
        point.Y.Should().BeApproximately(2, 1e-6);
        diagnostics.UnparseableGeometryRows.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnpairedLongitudeHeader_KeepsColumnAsAttribute()
    {
        var csv = """
            site,long,notes
            pier,very,north
            """;

        var (features, _) = await ReadAllAsync(csv);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeNull();
        features[0].Attributes["long"].Should().Be("very");
        features[0].Attributes["site"].Should().Be("pier");
        features[0].Attributes["notes"].Should().Be("north");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_HeuristicCoordinates_UnparseableValues_AreKeptAndCounted()
    {
        var csv = """
            name,lon,lat
            Broken,N/A,37.7
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        diagnostics.UnparseableGeometryRows.Should().Be(1);
        features.Should().ContainSingle();
        features[0].Geometry.Should().BeNull();
        features[0].Attributes["lon"].Should().Be("N/A");
        features[0].Attributes["lat"].Should().Be("37.7");
        features[0].Attributes["name"].Should().Be("Broken");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExplicitCoordinateColumns_OverrideHeuristics()
    {
        // "easting"/"northing" are not auto-detected names; explicit options must map them.
        var csv = """
            name,easting,northing,geom
            Capitol,-97.7404,30.2747,POINT(1 1)
            """;

        var (features, _) = await ReadAllAsync(csv, new CsvImportOptions
        {
            LongitudeColumn = "easting",
            LatitudeColumn = "northing"
        });

        features.Should().ContainSingle();
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        // Explicit mapping replaces the heuristics entirely: the "geom" WKT column
        // is ignored as a geometry source and preserved as a plain attribute.
        point.X.Should().BeApproximately(-97.7404, 1e-6);
        point.Y.Should().BeApproximately(30.2747, 1e-6);
        features[0].Attributes["geom"].Should().Be("POINT(1 1)");
        features[0].Attributes.Exists("easting").Should().BeFalse();
        features[0].Attributes.Exists("northing").Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExplicitCoordinateColumns_UnparseableValues_AreRecorded()
    {
        var csv = """
            name,easting,northing
            Bad,not-a-number,30.2747
            """;

        var (features, diagnostics) = await ReadAllAsync(csv, new CsvImportOptions
        {
            LongitudeColumn = "easting",
            LatitudeColumn = "northing"
        });

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeNull();
        diagnostics.UnparseableGeometryRows.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExplicitCoordinateColumn_Missing_ThrowsCsvImportOptionsException()
    {
        var csv = """
            name,lon,lat
            Capitol,-97.7404,30.2747
            """;

        var act = () => ReadAllAsync(csv, new CsvImportOptions
        {
            LongitudeColumn = "no_such_column",
            LatitudeColumn = "lat"
        });

        (await act.Should().ThrowAsync<CsvImportOptionsException>())
            .Which.Message.Should().Contain("no_such_column").And.Contain("Available columns");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_AddressColumn_GeocodesRowsAndKeepsAddressAttribute()
    {
        var csv = """
            name,address
            Capitol,"1100 Congress Ave, Austin, TX"
            Unknown,"nowhere at all"
            """;

        var geocoded = new List<string>();
        var (features, diagnostics) = await ReadAllAsync(csv, new CsvImportOptions
        {
            AddressColumn = "address",
            AddressGeocoder = (address, _) =>
            {
                geocoded.Add(address);
                return Task.FromResult(address.Contains("Congress")
                    ? new CsvGeocodedAddress(-97.7404, 30.2747)
                    : null);
            }
        });

        features.Should().HaveCount(2);
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-97.7404, 1e-6);
        // The address stays a row attribute (unlike coordinate source columns).
        features[0].Attributes["address"].Should().Be("1100 Congress Ave, Austin, TX");
        // The failed row imports without geometry and is recorded per-row (1-based).
        features[1].Geometry.Should().BeNull();
        diagnostics.GeocodeFailureCount.Should().Be(1);
        diagnostics.GeocodeFailures.Should().ContainSingle()
            .Which.Should().Be(new CsvGeocodeFailure(2, "nowhere at all"));
        geocoded.Should().Equal("1100 Congress Ave, Austin, TX", "nowhere at all");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_AddressColumn_RowCapExceeded_ThrowsCsvImportOptionsException()
    {
        var builder = new StringBuilder("name,address\n");
        for (var i = 0; i < 3; i++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"row{i},addr{i}\n");
        }

        var act = () => ReadAllAsync(builder.ToString(), new CsvImportOptions
        {
            AddressColumn = "address",
            MaxGeocodedRows = 2,
            AddressGeocoder = (_, _) => Task.FromResult<CsvGeocodedAddress?>(new CsvGeocodedAddress(0, 0))
        });

        (await act.Should().ThrowAsync<CsvImportOptionsException>())
            .Which.Message.Should().Contain("capped at 2");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_AddressAndCoordinateColumns_ThrowsCsvImportOptionsException()
    {
        var csv = """
            name,address,lon,lat
            Capitol,somewhere,-97.7,30.2
            """;

        var act = () => ReadAllAsync(csv, new CsvImportOptions
        {
            AddressColumn = "address",
            LongitudeColumn = "lon",
            LatitudeColumn = "lat"
        });

        (await act.Should().ThrowAsync<CsvImportOptionsException>())
            .Which.Message.Should().Contain("mutually exclusive");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_SemicolonFileWithDecimalCommaCoordinates_ImportsPoints()
    {
        var csv = """
            id;name;lon;lat
            1;München Marienplatz;11,575490;48,137393
            2;Köln Dom;6,958281;50,941278
            """;

        var (features, diagnostics) = await ReadAllAsync(csv);

        features.Should().HaveCount(2);
        var first = features[0].Geometry.Should().BeOfType<Point>().Subject;
        first.X.Should().Be(11.575490);
        first.Y.Should().Be(48.137393);
        features[1].Geometry.Should().BeOfType<Point>().Which.Y.Should().Be(50.941278);
        features[0].Attributes.Exists("lon").Should().BeFalse();
        diagnostics.UnparseableGeometryRows.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("id,lon,lat\n1,\"11,5\",\"48,1\"")]
    [InlineData("id;lon;lat\n1;1.234,5;48,1")]
    [InlineData("id;lon;lat\n1;1,234,5;48,1")]
    [InlineData("id\tx\ty\n1\t512,345\t678,901")]
    public async Task ReadStreamingAsync_AmbiguousCommaNumbers_AreNotReadAsCoordinates(string csv)
    {
        var (features, diagnostics) = await ReadAllAsync(csv);

        features.Should().ContainSingle().Which.Geometry.Should().BeNull();
        diagnostics.UnparseableGeometryRows.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name,lon,lat\nA,1,2,extra\nB,3,4\n", 1)]
    [InlineData("name,lon,lat\nA,1,2,\nB,3,4\n", 0)]
    [InlineData("name,lon,lat\nA,1,2, \nB,3,4\n", 0)]
    public async Task ReadStreamingAsync_FieldsBeyondHeader_AreCounted(string csv, int expectedRows)
    {
        var (features, diagnostics) = await ReadAllAsync(csv);

        features.Should().HaveCount(2);
        diagnostics.ExtraFieldRows.Should().Be(expectedRows);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name,lon,lat\nA,1,2\n")]
    [InlineData("name,wkt\nA,POINT(1 2)\n")]
    public async Task ReadStreamingAsync_GeometryColumns_AreReportedAsMapped(string csv)
    {
        var (_, diagnostics) = await ReadAllAsync(csv);

        diagnostics.GeometrySourceMapped.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name,place\nA,Austin\n")]
    [InlineData("name,lat\nA,2\n")]
    public async Task ReadStreamingAsync_NoGeometryColumn_IsReportedAsUnmapped(string csv)
    {
        var (_, diagnostics) = await ReadAllAsync(csv);

        diagnostics.GeometrySourceMapped.Should().BeFalse();
    }

    private static Task<(List<IFeature> Features, CsvGeometryDiagnostics Diagnostics)> ReadAllAsync(string csv)
        => ReadAllAsync(csv, options: null);

    private static async Task<(List<IFeature> Features, CsvGeometryDiagnostics Diagnostics)> ReadAllAsync(
        string csv,
        CsvImportOptions? options)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var diagnostics = new CsvGeometryDiagnostics();
        var features = new List<IFeature>();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(
            stream, delimiterOverride: null, diagnostics, options, CancellationToken.None))
        {
            features.Add(feature);
        }

        return (features, diagnostics);
    }
}
