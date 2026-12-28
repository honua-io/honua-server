// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Queries.Filters.GeoServicesSql;

public sealed partial class GeoServicesSqlParser
{
    private FunctionCall ParseIntervalLiteral()
    {
        var value = Match(TokenType.String)
            ? new Literal(Previous().Literal, LiteralType.Text)
            : Match(TokenType.Number)
                ? new Literal(Previous().Literal, LiteralType.Number) { RawNumericText = Previous().Lexeme }
                : throw Error("Expected an interval value after INTERVAL.");

        var startUnit = ConsumeIntervalUnit("Expected an interval unit after the interval value.");
        ConsumeOptionalIntervalPrecision(startUnit);

        if (!TryMatchKeyword("TO"))
        {
            return new FunctionCall("INTERVAL", [value, new Literal(startUnit, LiteralType.Text)]);
        }

        if (value.Type != LiteralType.Text)
        {
            throw Error("INTERVAL with a TO range qualifier requires a quoted interval literal.");
        }

        var endUnit = ConsumeIntervalUnit("Expected an ending interval unit after TO.");
        ConsumeOptionalIntervalPrecision(endUnit);
        if (!IsValidIntervalRange(startUnit, endUnit))
        {
            throw Error($"Unsupported INTERVAL range '{startUnit} TO {endUnit}'.");
        }

        return new FunctionCall("INTERVAL", [value, new Literal(startUnit, LiteralType.Text), new Literal(endUnit, LiteralType.Text)]);
    }

    private string ConsumeIntervalUnit(string message)
    {
        var unit = Consume(TokenType.Identifier, message).Lexeme;
        if (!_intervalUnits.Contains(unit))
        {
            throw Error($"Unsupported INTERVAL unit '{unit}'.");
        }

        return unit.ToUpperInvariant();
    }

    private void ConsumeOptionalIntervalPrecision(string unit)
    {
        if (!Match(TokenType.LeftParen))
        {
            return;
        }

        _ = ConsumeTypeArgument();
        if (string.Equals(unit, "SECOND", StringComparison.Ordinal) && Match(TokenType.Comma))
        {
            _ = ConsumeTypeArgument();
        }

        Consume(TokenType.RightParen, $"Expected ')' after INTERVAL {unit} precision.");
    }

    private static bool IsValidIntervalRange(string startUnit, string endUnit)
        => (startUnit, endUnit) switch
        {
            ("YEAR", "MONTH") => true,
            ("DAY", "HOUR") or ("DAY", "MINUTE") or ("DAY", "SECOND") => true,
            ("HOUR", "MINUTE") or ("HOUR", "SECOND") => true,
            ("MINUTE", "SECOND") => true,
            _ => false
        };

    private static Literal CreateTimeLiteral(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Invalid TIME literal.");
        }

        var time = ExactAttributeValues.ParseTime(value.Trim());
        return new Literal(time, LiteralType.Text);
    }
}
