// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    private static bool TryUpdateParenDepth(char paren, int position, ref int parenDepth, out string error)
    {
        error = "";
        parenDepth += paren == '(' ? 1 : -1;
        if (parenDepth < 0)
        {
            error = $"contains an unmatched ')' near position {position}";
            return false;
        }

        return true;
    }

    private static void SkipMapAlgebraNumber(string expr, ref int index)
    {
        while (index < expr.Length && (char.IsAsciiDigit(expr[index]) || expr[index] is '.' or 'e' or 'E'))
        {
            index++;
        }
    }

    private static bool? ConsumeMapAlgebraIdentifier(string expr, int bandCount, ref int index, out string error)
    {
        error = "";
        var start = index;
        while (index < expr.Length && char.IsAsciiLetterOrDigit(expr[index]))
        {
            index++;
        }

        var identifier = expr[start..index];
        if (identifier.Length == 1 && identifier[0] is >= 'A' and <= 'Z')
        {
            if (identifier[0] - 'A' >= bandCount)
            {
                error = $"references band variable '{identifier}' but only {bandCount} source raster(s) were supplied";
                return null;
            }

            return true;
        }

        if (MapAlgebraFunctions.Contains(identifier))
        {
            return false;
        }

        error = $"contains a disallowed identifier '{identifier}'";
        return null;
    }
}
