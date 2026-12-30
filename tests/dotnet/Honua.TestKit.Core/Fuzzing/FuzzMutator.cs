// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.TestKit.Fuzzing;

// Changes valid inputs at random, with the tokens and characters that matter to one format.
public sealed class FuzzMutator(Random random, string[] tokens, string alphabet)
{
    private const int MaxDuplicatedLength = 512;
    private static readonly byte[] BoundaryBytes = [0x00, 0xFF, 0x7F, 0x80];
    private static readonly double[] NonFiniteDoubles = [double.NaN, double.PositiveInfinity, double.NegativeInfinity];

    // Returns each seed unchanged once, then changed copies of the seeds in turn.
    public string Next(string[] seeds, int iteration)
    {
        ArgumentNullException.ThrowIfNull(seeds);
        return iteration < seeds.Length ? seeds[iteration] : Mutate(seeds[iteration % seeds.Length]);
    }

    // Returns a changed copy of a text.
    public string Mutate(string seed)
    {
        var text = new StringBuilder(seed);
        for (var changes = random.Next(1, 5); changes > 0; changes--)
        {
            ApplyChange(text);
        }

        return text.ToString();
    }

    // Returns the baseline unchanged at iteration 0, then changed copies or random bytes.
    public static byte[] NextBytes(Random random, byte[] baseline, int iteration)
    {
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(baseline);
        var copy = (byte[])baseline.Clone();
        if (iteration == 0 || copy.Length == 0)
        {
            return copy;
        }

        switch (random.Next(6))
        {
            case 0:
                random.NextBytes(copy);
                return copy;
            case 1:
                return copy[..random.Next(copy.Length)];
            case 2:
                copy[random.Next(copy.Length)] = BoundaryBytes[random.Next(BoundaryBytes.Length)];
                return copy;
            case 3 when copy.Length >= sizeof(double):
                BitConverter.TryWriteBytes(
                    copy.AsSpan(random.Next(copy.Length - sizeof(double) + 1)), NonFiniteDoubles[random.Next(NonFiniteDoubles.Length)]);
                return copy;
            case 4:
                var tail = new byte[random.Next(1, 17)];
                random.NextBytes(tail);
                return [.. copy, .. tail];
            default:
                for (var flips = random.Next(1, 6); flips > 0; flips--)
                {
                    copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                }

                return copy;
        }
    }

    private void ApplyChange(StringBuilder text)
    {
        var position = random.Next(text.Length + 1);
        switch (random.Next(6))
        {
            case 0 when position < text.Length:
                text.Remove(position, Math.Min(random.Next(1, 5), text.Length - position));
                break;
            case 1 when position < text.Length:
                text[position] = alphabet[random.Next(alphabet.Length)];
                break;
            case 2:
                text.Length = position;
                break;
            case 3 when text.Length is > 0 and < MaxDuplicatedLength:
                var start = random.Next(text.Length);
                text.Insert(position, text.ToString(start, Math.Min(random.Next(1, 16), text.Length - start)));
                break;
            case 4:
                text.Insert(position, alphabet[random.Next(alphabet.Length)]);
                break;
            default:
                text.Insert(position, tokens[random.Next(tokens.Length)]);
                break;
        }
    }
}
