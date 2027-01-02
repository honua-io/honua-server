// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalNoData
{
    internal static string? ValidateExplicitNoDataForType(double? explicitNoData, string? effectiveDataType)
    {
        if (!explicitNoData.HasValue || string.IsNullOrWhiteSpace(effectiveDataType) || CanHold(effectiveDataType, explicitNoData.Value))
        {
            return null;
        }

        return $"'noData' value '{explicitNoData.Value.ToString("R", CultureInfo.InvariantCulture)}' cannot be represented by output dataType '{effectiveDataType}'";
    }

    internal static string? UnionBandType(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return second;
        }

        if (string.IsNullOrWhiteSpace(second) || string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
        {
            return first;
        }

        var left = first.ToUpperInvariant();
        var right = second.ToUpperInvariant();
        if (IsComplexBandType(left) || IsComplexBandType(right))
        {
            return "CFloat64";
        }

        if (left == "FLOAT64" || right == "FLOAT64")
        {
            return "Float64";
        }

        if (left is "FLOAT32" or "FLOAT16" || right is "FLOAT32" or "FLOAT16")
        {
            var other = left is "FLOAT32" or "FLOAT16" ? right : left;
            return other is "INT32" or "UINT32" or "INT64" or "UINT64" ? "Float64" : "Float32";
        }

        return ParseIntegerBandType(left) is { } leftInt && ParseIntegerBandType(right) is { } rightInt
            ? UnionIntegerBandTypes(leftInt, rightInt)
            : null;
    }

    private static bool IsComplexBandType(string bandType)
        => bandType is "CINT16" or "CINT32" or "CFLOAT32" or "CFLOAT64";

    private static (bool Signed, int Bits)? ParseIntegerBandType(string bandType) => bandType switch
    {
        "BYTE" or "UINT8" => (false, 8),
        "INT8" => (true, 8),
        "UINT16" => (false, 16),
        "INT16" => (true, 16),
        "UINT32" => (false, 32),
        "INT32" => (true, 32),
        "UINT64" => (false, 64),
        "INT64" => (true, 64),
        _ => null,
    };

    private static string UnionIntegerBandTypes((bool Signed, int Bits) left, (bool Signed, int Bits) right)
    {
        if (left.Signed == right.Signed)
        {
            var bits = Math.Max(left.Bits, right.Bits);
            return left.Signed
                ? bits switch { 8 => "Int8", 16 => "Int16", 32 => "Int32", _ => "Int64" }
                : bits switch { 8 => "Byte", 16 => "UInt16", 32 => "UInt32", _ => "UInt64" };
        }

        var signedBits = left.Signed ? left.Bits : right.Bits;
        var unsignedBits = left.Signed ? right.Bits : left.Bits;
        if (signedBits > unsignedBits)
        {
            return signedBits switch { 16 => "Int16", 32 => "Int32", _ => "Int64" };
        }

        return unsignedBits switch
        {
            8 => "Int16",
            16 => "Int32",
            32 => "Int64",
            _ => "Float64",
        };
    }

    internal static bool AppendMosaicWarpMaskArgs(List<string> args, IReadOnlyList<string?> probeJsons)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(probeJsons);

        var summary = SummarizeMosaicProbes(probeJsons);
        if (!summary.HasAnyProbe)
        {
            return false;
        }

        if (summary.SharedNoData is { } noData
            && summary.BandTypes.TrueForAll(bandType => CanHold(bandType, noData)))
        {
            args.Add("-dstnodata");
            args.Add(noData.ToString("R", CultureInfo.InvariantCulture));
            return false;
        }

        // gdalwarp copies the output band layout, alpha included, from the first source.
        if (summary.FirstHasAlpha)
        {
            return false;
        }

        args.Add("-dstalpha");
        return true;
    }

    private readonly record struct MosaicProbeSummary
    {
        public bool HasAnyProbe { get; init; }
        public bool FirstHasAlpha { get; init; }
        public double? SharedNoData { get; init; }
        public required List<string> BandTypes { get; init; }
    }

    private static MosaicProbeSummary SummarizeMosaicProbes(IReadOnlyList<string?> probeJsons)
    {
        var hasAnyProbe = false;
        var allShareNoData = true;
        double? sharedNoData = null;
        var bandTypes = new List<string>();

        foreach (var json in probeJsons)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                allShareNoData = false;
                continue;
            }

            hasAnyProbe = true;
            bandTypes.AddRange(ReadAllBandTypes(json));
            var sourceNoData = ParseBandNoData(json);
            allShareNoData &= sourceNoData.HasValue
                && (!sharedNoData.HasValue || EqualityComparer<double>.Default.Equals(sharedNoData.Value, sourceNoData.Value));
            sharedNoData ??= sourceNoData;
        }

        return new MosaicProbeSummary
        {
            HasAnyProbe = hasAnyProbe,
            FirstHasAlpha = probeJsons is [var firstProbe, ..] && HasAlphaBand(firstProbe),
            SharedNoData = allShareNoData ? sharedNoData : null,
            BandTypes = bandTypes,
        };
    }
}
