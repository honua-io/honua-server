// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    private readonly record struct ParenUpdate(int Depth, string? Error);

    private enum IdentifierKind
    {
        Invalid,
        Function,
        BandVariable,
    }

    private readonly record struct IdentifierScan(IdentifierKind Kind, int NextIndex, string? Error);

    private static ParenUpdate UpdateParenDepth(char paren, int position, int parenDepth)
    {
        var nextDepth = parenDepth + (paren == '(' ? 1 : -1);
        return nextDepth < 0
            ? new(nextDepth, $"contains an unmatched ')' near position {position}")
            : new(nextDepth, null);
    }

    private static int SkipMapAlgebraNumber(string expr, int start)
    {
        var index = start;
        while (index < expr.Length && (char.IsAsciiDigit(expr[index]) || expr[index] is '.' or 'e' or 'E'))
        {
            index++;
        }

        return index;
    }

    private static IdentifierScan ConsumeMapAlgebraIdentifier(string expr, int bandCount, int start)
    {
        var index = start;
        while (index < expr.Length && char.IsAsciiLetterOrDigit(expr[index]))
        {
            index++;
        }

        var identifier = expr[start..index];
        if (identifier.Length == 1 && identifier[0] is >= 'A' and <= 'Z')
        {
            return identifier[0] - 'A' >= bandCount
                ? new(IdentifierKind.Invalid, index, $"references band variable '{identifier}' but only {bandCount} source raster(s) were supplied")
                : new(IdentifierKind.BandVariable, index, null);
        }

        return MapAlgebraFunctions.Contains(identifier)
            ? new(IdentifierKind.Function, index, null)
            : new(IdentifierKind.Invalid, index, $"contains a disallowed identifier '{identifier}'");
    }
}
