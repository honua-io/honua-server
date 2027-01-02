// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Queries.Filters.Fes20;

internal static class Fes20LiteralParser
{
    public static Literal Parse(string value, string? typeHint)
    {
        if (typeHint is null)
        {
            // An untyped FES literal takes its type from the property schema during
            // normalization. Preserve its lexical form here (including leading zeroes).
            return new Literal(value, LiteralType.Text);
        }

        try
        {
            return ParseTypedLiteralValue(value, typeHint);
        }
        catch (FormatException ex)
        {
            throw new Fes20ParseException(
                $"Cannot parse literal value '{value}' as {typeHint}: {ex.Message}",
                $"Invalid literal value for type '{Fes20Parser.DescribeName(typeHint)}'.",
                ex);
        }
        catch (OverflowException ex)
        {
            throw new Fes20ParseException(
                $"Literal value '{value}' overflows type {typeHint}: {ex.Message}",
                $"Literal value overflows type '{Fes20Parser.DescribeName(typeHint)}'.",
                ex);
        }
    }

    private static Literal ParseTypedLiteralValue(string value, string typeHint) => typeHint.ToLowerInvariant() switch
    {
        "string" or "xs:string" => new Literal(value, LiteralType.Text),
        "int" or "xs:int" => new Literal(int.Parse(value, CultureInfo.InvariantCulture), LiteralType.Number),
        "integer" or "xs:integer" => new Literal(ParseTypedInteger(value), LiteralType.Number),
        "double" or "xs:double" or "decimal" or "xs:decimal" => new Literal(ParseFiniteDouble(value, typeHint), LiteralType.Number),
        "boolean" or "xs:boolean" => new Literal(ParseTypedBoolean(value), LiteralType.Boolean),
        "date" or "xs:date" or "datetime" or "xs:datetime" => new Literal(
            DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
            LiteralType.DateTime),
        _ => new Literal(value, LiteralType.Text)
    };

    private static object ParseTypedInteger(string value)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
        {
            return longValue;
        }

        if (decimal.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decimalValue))
        {
            return decimalValue;
        }

        throw new FormatException("Invalid integer literal.");
    }

    private static bool ParseTypedBoolean(string value)
        => XsdBoolean.ParseOrNull(value) ?? throw new FormatException("Invalid boolean literal.");

    private static double ParseFiniteDouble(string value, string typeHint)
    {
        var parsed = double.Parse(value, CultureInfo.InvariantCulture);
        if (!double.IsFinite(parsed))
        {
            throw new Fes20ParseException(
                $"Literal value '{value}' is not a finite {typeHint} number.",
                $"Literal value must be a finite {typeHint} number.");
        }

        return parsed;
    }
}
