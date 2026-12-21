// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // NumPy element-wise functions the map-algebra allow-list admits. Mirrors
    // MapAlgebraExpression.AllowedFunctions in the worker.
    private static readonly HashSet<string> MapAlgebraFunctions = new(StringComparer.Ordinal)
    {
        "abs", "absolute", "minimum", "maximum", "sqrt", "exp", "log", "log10",
        "power", "where", "clip", "sign", "floor", "ceil", "mod", "fmod",
        "sin", "cos", "tan", "arctan", "nan_to_num"
    };

    // Mirror of MapAlgebraExpression.IsAllowed in the worker: gdal_calc.py eval()'s
    // the calc string, so an un-vetted expression is RCE. Admits only single-letter
    // band variables (within the supplied band count), numeric literals, a fixed
    // operator/grouping set, and an allow-list of NumPy functions.
    private static bool IsAllowedMapAlgebraExpression(string expression, int bandCount, out string error)
    {
        error = "";
        var expr = expression.Trim();
        if (expr.Length == 0)
        {
            error = "must not be empty";
            return false;
        }
        if (expr.Length > 2048)
        {
            error = "exceeds the maximum length of 2048 characters";
            return false;
        }

        var i = 0;
        var referencedAny = false;
        while (i < expr.Length)
        {
            var c = expr[i];
            if (char.IsWhiteSpace(c) || IsAllowedMapAlgebraSymbol(c))
            {
                i++;
                continue;
            }

            if (char.IsDigit(c) || c == '.')
            {
                while (i < expr.Length && (char.IsDigit(expr[i]) || expr[i] is '.' or 'e' or 'E'))
                {
                    i++;
                }
                continue;
            }

            if (char.IsAsciiLetter(c))
            {
                var start = i;
                while (i < expr.Length && char.IsAsciiLetterOrDigit(expr[i]))
                {
                    i++;
                }
                var identifier = expr[start..i];
                if (identifier.Length == 1 && identifier[0] is >= 'A' and <= 'Z')
                {
                    if (identifier[0] - 'A' >= bandCount)
                    {
                        error = $"references band variable '{identifier}' but only {bandCount} source raster(s) were supplied";
                        return false;
                    }
                    referencedAny = true;
                    continue;
                }
                if (MapAlgebraFunctions.Contains(identifier))
                {
                    continue;
                }
                error = $"contains a disallowed identifier '{identifier}'";
                return false;
            }

            error = $"contains a disallowed character '{c}'";
            return false;
        }

        if (!referencedAny)
        {
            error = "must reference at least one source band variable (A, B, …)";
            return false;
        }

        return true;
    }

    private static bool IsAllowedMapAlgebraSymbol(char c) => c switch
    {
        '+' or '-' or '*' or '/' or '%' or '(' or ')' or ',' or '.' => true,
        '<' or '>' or '=' or '!' or '&' or '|' or '^' or '~' => true,
        _ => false,
    };

    private const int MaxRemapEntries = 256;
    private const int MaxRemapLength = 16_384;

    // Mirror of GdalRasterReclassifyJobExecutor.TryBuildCalc's table parser: every
    // remap key/value must be numeric so the worker can fold it into a trusted calc.
    private static bool IsParseableRemap(string remap, out string error)
    {
        error = "";
        if (remap.Length > MaxRemapLength)
        {
            error = $"exceeds the maximum length of {MaxRemapLength.ToString(CultureInfo.InvariantCulture)} characters";
            return false;
        }

        var entries = remap.Split(';', MaxRemapEntries + 1, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            error = "must list at least one 'value:newValue' or 'lo..hi:newValue' entry";
            return false;
        }

        if (entries.Length > MaxRemapEntries)
        {
            error = $"exceeds the maximum of {MaxRemapEntries.ToString(CultureInfo.InvariantCulture)} entries";
            return false;
        }

        foreach (var entry in entries)
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == entry.Length - 1)
            {
                error = $"entry '{entry}' must have the form 'value:newValue' or 'lo..hi:newValue'";
                return false;
            }

            var keyPart = entry[..colon].Trim();
            var valuePart = entry[(colon + 1)..].Trim();
            if (!IsFiniteNumber(valuePart))
            {
                error = $"entry '{entry}' has a non-numeric output value";
                return false;
            }

            var range = keyPart.IndexOf("..", StringComparison.Ordinal);
            if (range >= 0)
            {
                var loRaw = keyPart[..range].Trim();
                var hiRaw = keyPart[(range + 2)..].Trim();
                if (!IsFiniteNumber(loRaw) || !IsFiniteNumber(hiRaw))
                {
                    error = $"entry '{entry}' has a non-numeric range bound";
                    return false;
                }
                if (double.Parse(hiRaw, CultureInfo.InvariantCulture) <= double.Parse(loRaw, CultureInfo.InvariantCulture))
                {
                    error = $"entry '{entry}' must have lo < hi";
                    return false;
                }
            }
            else if (!IsFiniteNumber(keyPart))
            {
                error = $"entry '{entry}' has a non-numeric key";
                return false;
            }
        }

        return true;
    }

    private static bool IsFiniteNumber(string raw)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && !double.IsNaN(value) && !double.IsInfinity(value);
}
