// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;

namespace Honua.TestKit.PropertyBased;

public sealed record NestedXmlOptions
{
    public required string Root { get; init; }
    public required string Namespace { get; init; }
    public required string Child { get; init; }
    public required int Depth { get; init; }
}

public static class AdversarialInputGenerators
{
    public const int DefaultSeed = 20261219;

    public static IReadOnlyList<string> NonFiniteNumberTokens() =>
    [
        "NaN",
        "-NaN",
        "Infinity",
        "-Infinity",
        "1e309",
        "-1e309",
        "1e9999",
        "1e-9999",
        "999999999999999999999999999999999999999",
        "-999999999999999999999999999999999999999",
        "1.7976931348623159e+308",
        "0e99999999",
        "1.0e+2147483647"
    ];

    public static IReadOnlyList<string> UnicodeAndControlPayloads() =>
    [
        "\0",
        "a\0b",
        "\uD800",
        "\uDC00",
        "\uD800a",
        "\uDC00\uD800",
        "\uFEFF",
        "\u202Edrop\u202C",
        "名前\0テスト",
        "🚀\uD83D",
        new string('a', 64) + "\uD800" + "\uDC00",
        new string('é', 512),
        "\r\n\t\v\f\u0085\u2028\u2029",
        "'; DROP TABLE layers; --",
        "\" OR \"1\"=\"1"
    ];

    public static IReadOnlyList<string> MaliciousXmlPayloads() =>
    [
        "<!DOCTYPE x [<!ENTITY a \"b\">]><r>&a;</r>",
        "<!DOCTYPE x [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><r>&xxe;</r>",
        "<!DOCTYPE lolz [<!ENTITY l0 \"lol\"><!ENTITY l1 \"&l0;&l0;&l0;&l0;\"><!ENTITY l2 \"&l1;&l1;&l1;&l1;\">]><r>&l2;</r>",
        "<?xml version=\"1.0\"?><!DOCTYPE foo SYSTEM \"http://127.0.0.1/x.dtd\"><foo/>",
        BuildNestedXml(new NestedXmlOptions
        {
            Root = "Filter",
            Namespace = "http://www.opengis.net/fes/2.0",
            Child = "Not",
            Depth = 200
        }),
        BuildNestedXml(new NestedXmlOptions
        {
            Root = "Envelope",
            Namespace = "http://schemas.xmlsoap.org/soap/envelope/",
            Child = "x",
            Depth = 200
        }),
        "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo><fes:ValueReference>a</fes:ValueReference><fes:Literal>"
            + new string('A', 200_000) + "</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>",
        "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo><fes:ValueReference>"
            + new string('a', 300) + "</fes:ValueReference><fes:Literal>1</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>"
    ];

    public static string BuildNestedXml(NestedXmlOptions options)
    {
        var sb = new StringBuilder();
        sb.Append('<').Append(options.Root).Append(" xmlns=\"").Append(options.Namespace).Append("\">");
        for (var i = 0; i < options.Depth; i++)
        {
            sb.Append('<').Append(options.Child).Append('>');
        }

        sb.Append("leaf");
        for (var i = 0; i < options.Depth; i++)
        {
            sb.Append("</").Append(options.Child).Append('>');
        }

        sb.Append("</").Append(options.Root).Append('>');
        return sb.ToString();
    }

    public static string BuildNestedParens(int depth, string core)
        => new string('(', depth) + core + new string(')', depth);

    public static string BuildChainedInfix(string atom, string op, int count)
    {
        var sb = new StringBuilder(count * (atom.Length + op.Length + 2));
        sb.Append(atom);
        for (var i = 1; i < count; i++)
        {
            sb.Append(' ').Append(op).Append(' ').Append(atom);
        }

        return sb.ToString();
    }

    public static string BuildNestedCql2JsonNot(int depth)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            sb.Append("{\"op\":\"not\",\"args\":[");
        }

        sb.Append("{\"op\":\"=\",\"args\":[{\"property\":\"a\"},1]}");
        for (var i = 0; i < depth; i++)
        {
            sb.Append("]}");
        }

        return sb.ToString();
    }

    public static string BuildNestedWktCollection(int depth)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            sb.Append("GEOMETRYCOLLECTION(");
        }

        sb.Append("POINT(0 0)");
        for (var i = 0; i < depth; i++)
        {
            sb.Append(')');
        }

        return sb.ToString();
    }

    public static byte[] BuildNestedWkbCollection(int depth)
    {
        using var ms = new MemoryStream();
        for (var i = 0; i < depth; i++)
        {
            ms.WriteByte(1);
            WriteUInt32(ms, 7);
            WriteUInt32(ms, 1);
        }

        ms.WriteByte(1);
        WriteUInt32(ms, 1);
        WriteDouble(ms, 0.0);
        WriteDouble(ms, 0.0);
        return ms.ToArray();
    }

    public static IReadOnlyList<byte[]> BoundaryWkbPayloads() =>
    [
        [],
        [0x01],
        [0x02, 0x01, 0x00, 0x00, 0x00],
        [0xFF, 0x01, 0x00, 0x00, 0x00],
        [0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xF8, 0x7F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xF0, 0x7F],
        [0x01, 0x02, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF],
        [0x01, 0x03, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF],
        [0x01, 0x07, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x7F],
        [0x01, 0x01, 0x00, 0x00, 0x20, 0xE6, 0x10, 0x00, 0x00],
        [0x01, 0xE9, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
        BuildNestedWkbCollection(35),
        BuildNestedWkbCollection(100)
    ];

    public static IReadOnlyList<string> MutatedCorpus(IReadOnlyList<string> seeds, int count, int seed = DefaultSeed)
    {
        var random = new Random(seed);
        var results = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var baseText = seeds[i % seeds.Count];
            results.Add(Mutate(baseText, random));
        }

        return results;
    }

    private static string Mutate(string input, Random random)
    {
        if (input.Length == 0)
        {
            return "\0";
        }

        var sb = new StringBuilder(input);
        var edits = random.Next(1, 5);
        for (var i = 0; i < edits && sb.Length > 0; i++)
        {
            switch (random.Next(5))
            {
                case 0:
                    sb.Insert(random.Next(sb.Length + 1), PickAdversarialToken(random));
                    break;
                case 1:
                    sb[random.Next(sb.Length)] = PickAdversarialChar(random);
                    break;
                case 2:
                    sb.Remove(random.Next(sb.Length), 1);
                    break;
                case 3:
                    var slice = Math.Min(sb.Length, random.Next(1, 8));
                    sb.Insert(random.Next(sb.Length + 1), sb.ToString(0, slice));
                    break;
                case 4:
                    sb.Insert(0, new string('(', random.Next(1, 6)));
                    break;
            }
        }

        return sb.ToString();
    }

    private static string PickAdversarialToken(Random random)
    {
        string[] tokens =
        [
            "(", ")", "[", "]", "{", "}", "'", "\"", "\\", "\0", "\uD800",
            ",", "/", ";", "--", "/*", "NaN", "Infinity", "1e309", "AND", "OR",
            "NOT", "null", "true", "S_INTERSECTS", "POINT(", "POLYGON(("
        ];
        return tokens[random.Next(tokens.Length)];
    }

    private static char PickAdversarialChar(Random random)
    {
        char[] specials = ['\0', '\n', '\r', '\t', '\'', '"', '\\', '<', '>', '&', '(', ')', ',', ';', ':', '.', '\uD800', '\uDC00', '\uFEFF', 'é', '名'];
        return random.Next(2) == 0 ? specials[random.Next(specials.Length)] : (char)random.Next(1, 127);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteDouble(Stream stream, double value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        stream.Write(buf);
    }
}
