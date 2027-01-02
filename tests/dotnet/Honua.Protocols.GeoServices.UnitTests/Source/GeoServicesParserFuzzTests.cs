// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

[Protocol(TestProtocols.FeatureServer)]
public sealed class GeoServicesParserFuzzTests
{
    private const int Iterations = 10_000;
    private const string Alphabet = "{}[](),:'\"+-0123456789eE \n";
    private static readonly string[] Tokens = ["NaN", "Infinity", "-Infinity", "1e400", "null", "[]", "{}", "{", "'", "\"", "\0", "\ufffd"];
    private static readonly FuzzTarget DatumTransformation = new("DatumTransformation");
    private static readonly FuzzTarget MeasureGeometry = new("MeasureGeometry");
    private static readonly FuzzTarget RasterIds = new("RasterIds");
    private static readonly FuzzTarget BandIds = new("BandIds");

    [UnitTest]
    [Operation(Operations.Query)]
    public void DatumTransformationParser_ChangedText_IsReadOrRefused()
    {
        string[] seeds =
        [
            "1241", "-1", "0", "{\"wkid\":1241}",
            "{\"geoTransforms\":[{\"wkid\":1241,\"transformForward\":true}]}",
            "{\"geoTransforms\":[]}"
        ];
        var mutator = new FuzzMutator(new Random(20260414), Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var text = mutator.Next(seeds, i);
            findings.Check(DatumTransformation, text, () => DatumTransformationParser.TryParse(text, out _, out _));
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void ImageServerMeasureGeometryParser_ChangedText_IsReadOrRefusedWithoutNonFiniteCoordinates()
    {
        string[] geometryTypes = ["esriGeometryPoint", "esriGeometryPolygon", "esriGeometryEnvelope", "unknown"];
        string[] seeds =
        [
            "-157.8,21.3",
            "-157.8,21.3,garbage",
            "{\"x\":1,\"y\":2,\"z\":1e400}",
            "{\"xmin\":0,\"ymin\":0,\"xmax\":1,\"ymax\":1}",
            "{\"rings\":[[[0,0],[1,0],[1,1],[0,0]]]}",
            "{\"rings\":[[[0,0],[1,0],[1,1e400],[0,0]]]}"
        ];
        var random = new Random(20260415);
        var mutator = new FuzzMutator(random, Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var text = mutator.Next(seeds, i);
            var geometryType = geometryTypes[random.Next(geometryTypes.Length)];
            findings.Check(MeasureGeometry, $"{geometryType} {text}", () =>
            {
                var result = ImageServerMeasureGeometryParser.ParseGeometry(new MeasureGeometryInput
                {
                    Raw = text,
                    GeometryType = geometryType,
                    ServiceSrid = 4326,
                    ParameterName = "fromGeometry"
                });
                if (result.IsValid && result.Geometry.Points.Any(
                    point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z ?? 0)))
                {
                    findings.Record("MeasureGeometry:non-finite", text);
                }

                return result.IsValid;
            });
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void ImageServerCatalogIdParser_ChangedText_IsReadOrRefused()
    {
        string[] seeds = ["[1,2,3]", "1,2,3", "[0,2147483647]", "-1,0,99999999999999999999", "[]", "[[1]]"];
        var mutator = new FuzzMutator(new Random(20260422), Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var text = mutator.Next(seeds, i);
            findings.Check(RasterIds, text, () => ImageServerCatalogIdParser.TryParseRasterIds(text, out _, out _));
            findings.Check(BandIds, text, () => ImageServerCatalogIdParser.TryParseBandIds(text, out _, out _));
        });

        findings.AssertEmpty();
    }
}
