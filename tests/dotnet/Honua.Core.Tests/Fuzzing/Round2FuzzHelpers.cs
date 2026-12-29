// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Fuzzing;

internal sealed class Round2FuzzFindings
{
    private const int MaxRecordedFindings = 20;
    private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);

    public int Iteration { get; set; }

    public void Record(string label, string detail)
    {
        if (_items.Count < MaxRecordedFindings)
        {
            _items.TryAdd(label, $"iter={Iteration}: {detail}");
        }
    }

    public void CheckNoMaskedBug(string target, Exception ex)
    {
        var current = ex.InnerException;
        while (current is not null)
        {
            if (current is NullReferenceException or IndexOutOfRangeException or InvalidCastException
                or DivideByZeroException or KeyNotFoundException or ArgumentOutOfRangeException)
            {
                Record(
                    $"{target}:masked:{current.GetType().Name}:{current.TargetSite?.Name}",
                    $"{ex.GetType().Name} -> {current.GetType().Name}: {current.Message}");
                return;
            }

            current = current.InnerException;
        }
    }

    public void CheckFiniteGeometry(string target, Geometry? geometry)
    {
        if (geometry is { IsEmpty: false } && !FiniteCoordinateValidator.HasOnlyFiniteCoordinates(geometry))
        {
            Record($"{target}:non-finite-geometry", geometry.AsText());
        }
    }

    public void AssertEmpty()
        => _items.Should().BeEmpty(string.Join("\n", _items.Select(kv => $"{kv.Key}: {kv.Value}")));
}

internal static class Round2FuzzHelpers
{
    public const int TargetIterations = 10_000;
    public const int ExtendedIterations = 12_000;

    private static readonly byte[] BoundaryBytes = [0x00, 0xFF, 0x7F, 0x80];
    private static readonly double[] NonFiniteDoubles = [double.NaN, double.PositiveInfinity, double.NegativeInfinity];
    private static readonly string[] AdversarialTokens =
    [
        "NaN", "Infinity", "-Infinity", "1e400", "-1e400", "2147483648", "-2147483649",
        "\"\"", "''", "()", "<![CDATA[x]]>", "<x/>", "</ele>", "sep=\"", "&#0;"
    ];

    public static byte[] MutateBytes(Random rng, byte[] baseline, int maxRandomLength)
    {
        var mode = rng.Next(6);
        if (mode == 0)
        {
            return RandomByteBuffer(rng, maxRandomLength);
        }

        if (mode == 1 && baseline.Length > 0)
        {
            return baseline[..rng.Next(0, baseline.Length)];
        }

        var copy = (byte[])baseline.Clone();
        if (copy.Length == 0)
        {
            return copy;
        }

        if (mode == 2)
        {
            copy[rng.Next(copy.Length)] = BoundaryBytes[rng.Next(BoundaryBytes.Length)];
            return copy;
        }

        FlipRandomBits(rng, copy);
        if (mode == 4)
        {
            return [.. copy, .. RandomByteBuffer(rng, 16, minLength: 1)];
        }

        if (mode == 5 && copy.Length >= 8)
        {
            InjectNonFiniteDouble(rng, copy);
        }

        return copy;
    }

    public static string MutateString(Random rng, string seed)
    {
        var sb = new StringBuilder(seed);
        var ops = rng.Next(1, 5);
        for (var i = 0; i < ops; i++)
        {
            ApplyStringMutation(rng, sb);
        }

        return sb.ToString();
    }

    private static byte[] RandomByteBuffer(Random rng, int maxLength, int minLength = 0)
    {
        var buffer = new byte[rng.Next(minLength, maxLength + 1)];
        rng.NextBytes(buffer);
        return buffer;
    }

    private static void FlipRandomBits(Random rng, byte[] copy)
    {
        var flips = rng.Next(1, Math.Min(6, copy.Length + 1));
        for (var i = 0; i < flips; i++)
        {
            copy[rng.Next(copy.Length)] ^= (byte)(1 << rng.Next(8));
        }
    }

    private static void InjectNonFiniteDouble(Random rng, byte[] copy)
    {
        var offset = rng.Next(copy.Length - 7);
        var special = BitConverter.GetBytes(NonFiniteDoubles[rng.Next(NonFiniteDoubles.Length)]);
        Buffer.BlockCopy(special, 0, copy, offset, 8);
    }

    private static void ApplyStringMutation(Random rng, StringBuilder sb)
    {
        switch (rng.Next(6))
        {
            case 0 when sb.Length > 0:
                var pos = rng.Next(sb.Length);
                sb.Remove(pos, Math.Min(rng.Next(1, 5), sb.Length - pos));
                break;
            case 1:
                const string alphabet = "<>/=\"'[],{}():;., \t\r\n0123456789+-eEnNaAiI\0\ufffd";
                sb.Insert(rng.Next(sb.Length + 1), alphabet[rng.Next(alphabet.Length)]);
                break;
            case 2 when sb.Length > 0:
                sb[rng.Next(sb.Length)] = (char)rng.Next(0, 128);
                break;
            case 3 when sb.Length > 0:
                sb.Length = rng.Next(0, sb.Length);
                break;
            case 4:
                sb.Insert(rng.Next(sb.Length + 1), AdversarialTokens[rng.Next(AdversarialTokens.Length)]);
                break;
            default:
                DuplicateSlice(rng, sb);
                break;
        }
    }

    private static void DuplicateSlice(Random rng, StringBuilder sb)
    {
        if (sb.Length is > 0 and < 512)
        {
            var start = rng.Next(sb.Length);
            var len = Math.Min(rng.Next(1, 16), sb.Length - start);
            sb.Insert(rng.Next(sb.Length + 1), sb.ToString(start, len));
        }
    }
}
