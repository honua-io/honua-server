// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;

namespace Honua.Db.Postgres.Queries.Filters;

internal partial class PostgresSqlFilterTranslator
{
    private string TranslateIntervalFunction(FunctionCall function, FilterTranslationContext context)
        => function.Arguments.Count switch
        {
            2 => TranslateSingleUnitInterval(function, context),
            3 => TranslateRangeInterval(function, context),
            _ => throw new ArgumentException("INTERVAL requires a supported value and unit.")
        };

    private string TranslateSingleUnitInterval(FunctionCall function, FilterTranslationContext context)
    {
        if (function.Arguments[0] is not Literal value ||
            function.Arguments[1] is not Literal { Value: string unitText } ||
            value.Type is not (LiteralType.Text or LiteralType.Number))
        {
            throw new ArgumentException("INTERVAL requires a supported value and unit.");
        }

        var singleUnit = unitText.ToUpperInvariant() switch
        {
            "YEAR" => "year",
            "MONTH" => "month",
            "DAY" => "day",
            "HOUR" => "hour",
            "MINUTE" => "minute",
            "SECOND" => "second",
            _ => throw new ArgumentException("INTERVAL requires a supported value and unit.")
        };

        var translatedValue = TranslateExpression(value, context);
        if (value.Type == LiteralType.Number)
        {
            translatedValue = $"({translatedValue})::text";
        }

        return $"({translatedValue} || ' {singleUnit}')::interval";
    }

    private string TranslateRangeInterval(FunctionCall function, FilterTranslationContext context)
    {
        if (function.Arguments[0] is not Literal { Type: LiteralType.Text } rangeValue ||
            function.Arguments[1] is not Literal { Value: string startText } ||
            function.Arguments[2] is not Literal { Value: string endText })
        {
            throw new ArgumentException("INTERVAL requires a supported value and unit.");
        }

        var qualifier = (startText.ToUpperInvariant(), endText.ToUpperInvariant()) switch
        {
            ("YEAR", "MONTH") => "year to month",
            ("DAY", "HOUR") => "day to hour",
            ("DAY", "MINUTE") => "day to minute",
            ("DAY", "SECOND") => "day to second",
            ("HOUR", "MINUTE") => "hour to minute",
            ("HOUR", "SECOND") => "hour to second",
            ("MINUTE", "SECOND") => "minute to second",
            _ => throw new ArgumentException($"Unsupported INTERVAL range '{startText} TO {endText}'.")
        };

        var translatedRangeValue = TranslateExpression(rangeValue, context);
        return $"CAST({translatedRangeValue} AS interval {qualifier})";
    }
}
