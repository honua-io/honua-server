// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Fuzzing;

public sealed class Round2TextAndXmlFormatFuzzTests
{
    private static readonly ImportLimits SmallLimits = new()
    {
        MaxVertices = 256,
        MaxRings = 32,
        MaxSingleFeatureBytes = 64 * 1024,
        MaxMemoryBytes = 256 * 1024
    };

    private static readonly GpxFormatReader.GpxReaderLimits GpxLimits =
        new(64 * 1024, 32) { Import = SmallLimits };

    [UnitTest]
    public async Task KmlFormatReader_SeededAdversarialFuzz_NeverCrashesOrLeaksNonFinite()
    {
        var rng = new Random(20260405);
        string[] seeds =
        [
            "<kml><Document><Placemark><name>A</name><Point><coordinates>-157.8,21.3,10</coordinates></Point></Placemark></Document></kml>",
            "<kml><Placemark><LineString><coordinates>0,0 1,1 2,2</coordinates></LineString></Placemark></kml>",
            "<kml><Placemark><Polygon><outerBoundaryIs><LinearRing><coordinates>0,0 1,0 1,1 0,0</coordinates></LinearRing></outerBoundaryIs><innerBoundaryIs><LinearRing><coordinates>0.2,0.2 0.4,0.2 0.4,0.4 0.2,0.2</coordinates></LinearRing></innerBoundaryIs></Polygon></Placemark></kml>",
            "<kml xmlns:gx=\"http://www.google.com/kml/ext/2.2\"><Placemark><gx:MultiTrack><gx:Track><gx:coord>-157.8 21.3 5</gx:coord><gx:coord>-157.7 21.4</gx:coord></gx:Track></gx:MultiTrack></Placemark></kml>",
            "<kml><Placemark><ExtendedData><Data name=\"k\"><value><b>hi</b></value></Data><SimpleData name=\"s\">1</SimpleData></ExtendedData><MultiGeometry><Point><coordinates>1,2</coordinates></Point></MultiGeometry></Placemark></kml>",
            "<kml><Placemark><Point><coordinates>NaN,21.3</coordinates></Point></Placemark></kml>",
            "<kml><Placemark><Point><coordinates>1,2,Infinity</coordinates></Point></Placemark></kml>",
            "<kml><Placemark><LinearRing><coordinates>0,0 1,0 1,1</coordinates></LinearRing></Placemark></kml>"
        ];
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.TargetIterations; i++)
        {
            findings.Iteration = i;
            var xml = i < seeds.Length ? seeds[i] : Round2FuzzHelpers.MutateString(rng, seeds[i % seeds.Length]);
            await ProbeKmlAsync(xml, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    public async Task GpxFormatReader_SeededAdversarialFuzz_NeverCrashesOrLeaksNonFinite()
    {
        var rng = new Random(20260406);
        string[] seeds =
        [
            "<gpx version=\"1.1\"><wpt lat=\"21.3\" lon=\"-157.8\"><ele>12.5</ele><name>P</name></wpt></gpx>",
            "<gpx version=\"1.1\"><trk><name>T</name><trkseg><trkpt lat=\"1\" lon=\"2\"><ele>3</ele></trkpt><trkpt lat=\"2\" lon=\"3\"/></trkseg></trk></gpx>",
            "<gpx version=\"1.1\"><rte><name>R</name><rtept lat=\"1\" lon=\"2\"><ele><child/></ele></rtept></rte></gpx>",
            "<gpx version=\"1.1\"><trk><trkseg><trkpt lat=\"1\" lon=\"2\"><ele>NaN</ele></trkpt></trkseg></trk></gpx>",
            "<gpx version=\"1.1\"><wpt lat=\"Infinity\" lon=\"1\"><ele/></wpt></gpx>",
            "<gpx version=\"1.1\"><wpt lat=\"1\" lon=\"2\"><ele><x/></ele><extensions><a/></extensions></wpt></gpx>"
        ];
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.TargetIterations; i++)
        {
            findings.Iteration = i;
            var xml = i < seeds.Length ? seeds[i] : Round2FuzzHelpers.MutateString(rng, seeds[i % seeds.Length]);
            await ProbeGpxAsync(xml, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    public async Task CsvFormatReader_SeededAdversarialFuzz_NeverCrashesOrLeaksNonFinite()
    {
        var rng = new Random(20260407);
        string[] seeds =
        [
            "id,lon,lat,name\n1,-157.8,21.3,\"alpha\"\n2,NaN,Infinity,\"b\"",
            "sep=;\nid;lon;lat\n1;11,575;48,137\n2;1e400;0",
            "sep=\"\n\"a\"\"b\"\"c\"\n1\"2\"3",
            "id,wkt\n1,\"POINT(1 2)\"\n2,\"LINESTRING(0 0, 1 1)\"",
            "a,a,a,lon,lat\n1,2,3,bad,4\n\"multi\nline\",2,3,1,2",
            "x,y\n1,2\n3,\"unclosed",
            "\uFEFFsep=,\nid,lat,lon\n1,21.3,-157.8"
        ];
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.TargetIterations; i++)
        {
            findings.Iteration = i;
            var csv = i < seeds.Length ? seeds[i] : Round2FuzzHelpers.MutateString(rng, seeds[i % seeds.Length]);
            await ProbeCsvAsync(csv, findings);
        }

        findings.AssertEmpty();
    }

    private static async Task ProbeKmlAsync(string xml, Round2FuzzFindings findings)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml), writable: false);
            var count = 0;
            await foreach (var feature in KmlFormatReader.ReadStreamingAsync(stream, SmallLimits, CancellationToken.None))
            {
                findings.CheckFiniteGeometry("Kml", feature.Geometry);
                if (++count > 128)
                {
                    break;
                }
            }
        }
        catch (InvalidDataException ex)
        {
            findings.CheckNoMaskedBug("Kml", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"Kml:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | xml={Truncate(xml)}");
        }
    }

    private static async Task ProbeGpxAsync(string xml, Round2FuzzFindings findings)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml), writable: false);
            var count = 0;
            await foreach (var feature in GpxFormatReader.ReadStreamingAsync(stream, GpxLimits, CancellationToken.None))
            {
                findings.CheckFiniteGeometry("Gpx", feature.Geometry);
                if (++count > 128)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            findings.CheckNoMaskedBug("Gpx", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"Gpx:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | xml={Truncate(xml)}");
        }
    }

    private static async Task ProbeCsvAsync(string csv, Round2FuzzFindings findings)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(csv);
            using var s1 = new MemoryStream(bytes, writable: false);
            _ = await CsvFormatReader.TryDetectGeometrySridAsync(s1, CancellationToken.None);

            using var s2 = new MemoryStream(bytes, writable: false);
            var diagnostics = new CsvGeometryDiagnostics();
            var count = 0;
            await foreach (var feature in CsvFormatReader.ReadStreamingAsync(s2, null, diagnostics, null, CancellationToken.None))
            {
                findings.CheckFiniteGeometry("Csv", feature.Geometry);
                if (++count > 128)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CsvImportOptionsException)
        {
            findings.CheckNoMaskedBug("Csv", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"Csv:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{ex.Message} | csv={Truncate(csv)}");
        }
    }

    private static string Truncate(string s) => s.Length <= 120 ? s : s[..120];
}
