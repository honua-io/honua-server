// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Spec.Domain;

namespace Honua.Core.Features.Spec.Services;

internal static class SpecContentHashCalculator
{
    private const char UnitSeparator = '\x1F';
    private const char RecordSeparator = '\x1E';

    public static string Compute(
        string grammarVersion,
        string processFamilyVersion,
        CanonicalSpecNode node,
        IReadOnlyDictionary<string, string> inputHashes)
    {
        ArgumentNullException.ThrowIfNull(grammarVersion);
        ArgumentNullException.ThrowIfNull(processFamilyVersion);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(inputHashes);

        var builder = new StringBuilder(256);
        AppendFramed(builder, grammarVersion);
        AppendFramed(builder, processFamilyVersion);
        AppendFramed(builder, node.Id);
        AppendFramed(builder, node.Kind.ToString());
        AppendFramed(builder, node.Op ?? string.Empty);

        // Canonical fragment participates when provided. Fall back to
        // deterministic serialisation of Parameters + SourcePins + Inputs so
        // the hash remains stable even without an upstream-canonicalised
        // fragment. Inputs must participate keyed by parameter name so that
        // swapping two @node bindings (e.g. left/right) produces a distinct
        // hash even though the outer inputHashes set is unchanged, and so
        // scalar literals are not silently dropped.
        if (!string.IsNullOrEmpty(node.CanonicalFragment))
        {
            builder.Append('F');
            AppendFramed(builder, node.CanonicalFragment);
        }
        else
        {
            builder.Append('P');
            AppendSortedPairs(builder, node.Parameters);
            builder.Append('S');
            AppendSortedPairs(builder, node.SourcePins);
            builder.Append('I');
            AppendSortedInputs(builder, node.Inputs, inputHashes);
        }

        // Sort input hashes by key for deterministic ordering.
        builder.Append('H').Append(inputHashes.Count).Append(RecordSeparator);
        foreach (var key in inputHashes.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            AppendFramed(builder, key);
            AppendFramed(builder, inputHashes[key]);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(builder.Length));
        try
        {
            var byteCount = Encoding.UTF8.GetBytes(builder.ToString(), buffer);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(buffer.AsSpan(0, byteCount), hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void AppendFramed(StringBuilder builder, string value)
        => builder.Append(value.Length).Append(':').Append(value).Append(UnitSeparator);

    private static void AppendSortedPairs(StringBuilder builder, IReadOnlyDictionary<string, string> pairs)
    {
        builder.Append(pairs.Count).Append(RecordSeparator);
        foreach (var key in pairs.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            AppendFramed(builder, key);
            AppendFramed(builder, pairs[key]);
        }
    }

    private static void AppendSortedInputs(
        StringBuilder builder,
        IReadOnlyDictionary<string, string> inputs,
        IReadOnlyDictionary<string, string> inputHashes)
    {
        // Sort by parameter name to preserve key-order stability, then emit a
        // discriminator so a scalar that happens to match a hex digest cannot
        // collide with a resolved reference.
        //   'R' -> @node reference resolved to an upstream content hash
        //   'L' -> scalar literal preserved verbatim
        builder.Append(inputs.Count).Append(RecordSeparator);
        foreach (var key in inputs.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            AppendFramed(builder, key);
            var value = inputs[key];
            if (value.Length >= 2 && value[0] == '@' &&
                inputHashes.TryGetValue(value[1..], out var resolved))
            {
                builder.Append('R');
                AppendFramed(builder, resolved);
            }
            else
            {
                builder.Append('L');
                AppendFramed(builder, value);
            }
        }
    }

    public static string HashBytes(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }
}
