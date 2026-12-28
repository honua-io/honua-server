// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Fuzzing;

internal static class ParserFuzzHelpers
{
    public const int FastFuzzIterationsPerParser = 2_000;
    public const string FesNamespaces =
        "xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\"";

    public static void AssertNoMaskedBug(Exception ex)
    {
        var inner = ex.InnerException;
        if (inner is null)
        {
            return;
        }

        inner.Should().NotBeOfType<NullReferenceException>();
        inner.Should().NotBeOfType<IndexOutOfRangeException>();
        inner.Should().NotBeOfType<InvalidCastException>();
        inner.Should().NotBeOfType<DivideByZeroException>();
        inner.Should().NotBeOfType<KeyNotFoundException>();
        inner.Should().NotBeOfType<ArgumentOutOfRangeException>();
    }

    public static void AssertExpressionInvariants(FilterExpression root)
    {
        var stack = new Stack<FilterExpression>();
        var wkbReader = new WKBReader();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Literal { Value: double d })
            {
                double.IsFinite(d).Should().BeTrue();
            }

            if (current is GeometryLiteral gl)
            {
                FiniteCoordinateValidator.HasOnlyFiniteCoordinates(wkbReader.Read(gl.Wkb)).Should().BeTrue();
            }

            foreach (var child in FilterExpressionNormalizer.EnumerateChildren(current))
            {
                stack.Push(child);
            }
        }
    }

    public static string MutateString(Random rng, string s)
    {
        var sb = new StringBuilder(s);
        var ops = rng.Next(1, 4);
        for (var i = 0; i < ops && sb.Length > 0; i++)
        {
            ApplyRandomMutation(rng, sb);
        }

        return sb.ToString();
    }

    public static string GenerateTokenSoup(Random rng, string[] tokens, int maxCount)
    {
        var n = rng.Next(1, maxCount + 1);
        var sb = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(tokens[rng.Next(tokens.Length)]);
        }

        return sb.ToString();
    }

    public static string RandomWkt(Random rng)
    {
        string[] prefixes = ["", "SRID=4326;", "SRID=0;", "SRID=2147483648;"];
        string[] types = ["POINT", "LINESTRING", "POLYGON", "MULTIPOINT", "GEOMETRYCOLLECTION"];
        string[] nums = ["0", "1", "-1", "1e309", "NaN", "Infinity", "0.5"];
        var body = string.Join(", ", Enumerable.Range(0, rng.Next(0, 5))
            .Select(_ => $"{nums[rng.Next(nums.Length)]} {nums[rng.Next(nums.Length)]}"));
        return $"{prefixes[rng.Next(prefixes.Length)]}{types[rng.Next(types.Length)]}{new string('(', rng.Next(1, 3))}{body}{new string(')', rng.Next(0, 3))}";
    }

    public static byte[] MutateBytes(Random rng, byte[] src)
    {
        var copy = (byte[])src.Clone();
        var ops = rng.Next(1, 4);
        for (var i = 0; i < ops && copy.Length > 0; i++)
        {
            if (rng.Next(2) == 0)
            {
                copy[rng.Next(copy.Length)] ^= (byte)(1 << rng.Next(8));
            }
            else
            {
                Array.Resize(ref copy, rng.Next(0, copy.Length + 6));
            }
        }

        return copy;
    }

    private static void ApplyRandomMutation(Random rng, StringBuilder sb)
    {
        switch (rng.Next(5))
        {
            case 0:
                sb.Remove(rng.Next(sb.Length), 1);
                break;
            case 1:
                const string chars = "()[]{}.,;:'\"\\/=<>!+-*%^0123456789eEnNaAiI \0\ud800";
                sb.Insert(rng.Next(sb.Length + 1), chars[rng.Next(chars.Length)]);
                break;
            case 2:
                sb[rng.Next(sb.Length)] = (char)rng.Next(0, 128);
                break;
            case 3:
                sb.Length = rng.Next(0, sb.Length);
                break;
            default:
                string[] bad = ["NaN", "Infinity", "1e999", "''", "()", "NULL"];
                sb.Insert(rng.Next(sb.Length + 1), bad[rng.Next(bad.Length)]);
                break;
        }
    }
}
