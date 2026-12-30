// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;

namespace Honua.Server.Tests.Features.Protocols.OgcClassic;

public sealed class WfsOgcParserFuzzTests
{
    private const int Iterations = 10_000;
    private const string Alphabet = "0123456789+-.:T,{}[]\" \n";

    private static readonly string[] Tokens = ["INF", "-INF", "NaN", "1e400", "\0", "\u0001", "\ufffd", "xmlns", ":", "[]", "{}", "null"];

    private static readonly MetadataV2Field[] Fields =
    [
        new MetadataV2Field { Name = "i", Type = MetadataV2FieldType.Integer },
        new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.BigInteger },
        new MetadataV2Field { Name = "d", Type = MetadataV2FieldType.Double },
        new MetadataV2Field { Name = "f", Type = MetadataV2FieldType.Float },
        new MetadataV2Field { Name = "dec", Type = MetadataV2FieldType.Decimal },
        new MetadataV2Field { Name = "flag", Type = MetadataV2FieldType.Boolean },
        new MetadataV2Field { Name = "ts", Type = MetadataV2FieldType.TimestampOffset }
    ];

    private static readonly string[] ValueSeeds = ["0", "-001.250", "+.5", ".", "INF", "+INF", "-INF", "NaN", "1e400", "true", "2026-01-01T00:00:00", "2026-01-01T00:00:00.123456"];
    private static readonly string[] WfsJsonSeeds =
    [
        "{\"namespace\":{\"prefix\":\"app\",\"uri\":\"http://example.org/app\"},\"legacyEncoding\":{\"omitNullProperties\":true,\"hiddenFields\":[\"a\"],\"wfs10BoundedBy\":{\"srsName\":\"EPSG:4326\",\"coordinates\":\"0,0 1,1\"}}}",
        "{\"namespace\":{\"prefix\":\"xml\",\"uri\":\"/local/path\"},\"legacyEncoding\":{\"wfs10Schema\":\"<xs:schema/>\"}}"
    ];

    private static readonly string[] DimensionJsonSeeds =
    [
        "{\"dimensions\":[{\"name\":\"elevation\",\"units\":\"m\",\"extent\":\"0/100\"},{\"identifier\":\"band\",\"values\":[100,\"200\"]}]}",
        "{\"dimensions\":[{\"name\":\"time\",\"extent\":\"2020/2021\"},{\"identifier\":\"time\",\"values\":[\"a\"]}]}"
    ];

    private static readonly string[] BboxSeeds = ["0,0,10,10", "0,0,10,10,EPSG:4326", "1,2,3", "0,0,,10", "NaN,0,1,1"];

    private static readonly FuzzTarget LexicalValue = new("WfsLexicalValue");
    private static readonly FuzzTarget Bbox = new("WfsBbox", typeof(Wfs20Handler.WfsQueryException));
    private static readonly FuzzTarget DeclaredEncoding = new("WfsDeclaredEncoding", typeof(JsonException));
    private static readonly FuzzTarget WmsDimensions = new("WmsDimensions", typeof(JsonException));
    private static readonly FuzzTarget WmtsDimensions = new("WmtsDimensions", typeof(JsonException));

    [UnitTest]
    public void WfsXsdLexicalValues_ChangedValues_AreReadOrRefused()
        => Fuzz(LexicalValue, (20260419, ValueSeeds), static text =>
            Array.FindAll(Fields, field => WfsXsdLexicalValues.Parse(field, text) is not null).Length > 0);

    [UnitTest]
    public void SplitBbox_ChangedBoxes_AreReadOrRefused()
        => Fuzz(Bbox, (20260430, BboxSeeds), static text =>
        {
            _ = Wfs20Handler.SplitBbox(text);
            return true;
        });

    [UnitTest]
    public void WfsDeclaredEncoding_ChangedExtension_IsReadOrRefused()
        => Fuzz(DeclaredEncoding, (20260501, WfsJsonSeeds), static text =>
        {
            _ = WfsDeclaredEncoding.Read(ResourceWithExtension("wfs", text));
            return true;
        });

    [UnitTest]
    public void OgcClassicDeclaredDimensions_ChangedExtension_IsReadOrRefused()
    {
        Fuzz(WmsDimensions, (20260502, DimensionJsonSeeds), static text =>
        {
            var resource = ResourceWithExtension("wms", text);
            _ = OgcClassicDeclaredDimensions.HasWmsTimeDimension(resource);
            return OgcClassicDeclaredDimensions.ReadWmsDimensions(resource).Length > 0;
        });
        Fuzz(WmtsDimensions, (20260503, DimensionJsonSeeds), static text =>
        {
            var resource = ResourceWithExtension("wmts", text);
            _ = OgcClassicDeclaredDimensions.IsWmtsQueryable(resource);
            return OgcClassicDeclaredDimensions.ReadWmtsDimensions(resource).Length > 0;
        });
    }

    private static MetadataV2Object ResourceWithExtension(string key, string json)
    {
        using var document = JsonDocument.Parse(json);
        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource:fuzz", Name = "fuzz" },
            Extensions = ImmutableDictionary<string, JsonElement>.Empty.Add(key, document.RootElement.Clone())
        };
    }

    private static void Fuzz(FuzzTarget target, (int RandomSeed, string[] Texts) seeds, Func<string, bool> parse)
    {
        var mutator = new FuzzMutator(new Random(seeds.RandomSeed), Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var text = mutator.Next(seeds.Texts, i);
            findings.Check(target, text, () => parse(text));
        });

        findings.AssertEmpty();
    }
}
