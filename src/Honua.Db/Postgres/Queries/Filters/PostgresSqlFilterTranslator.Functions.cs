// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Postgres.Queries.Filters;

internal partial class PostgresSqlFilterTranslator
{
    private string FormatJsonAttributeText(string fieldName)
        => $"NULLIF({QuoteIdentifier(_attributesColumn)} ->> '{EscapeSqlLiteral(fieldName)}', '')";

    private string TranslateTotalOffsetMinutes(FunctionCall function, FilterTranslationContext context)
    {
        if (function.Arguments.Count != 1)
        {
            throw new ArgumentException("TOTALOFFSETMINUTES requires one argument");
        }

        if (function.Arguments[0] is PropertyReference property && context.TryGetField(property.PropertyName) is { } field)
        {
            if (field.Type != MetadataV2FieldType.TimestampOffset || !_useJsonAttributes)
            {
                throw new ArgumentException(
                    $"TOTALOFFSETMINUTES requires a timestamp-with-offset field; '{field.Name}' does not retain an offset.");
            }

            var text = FormatJsonAttributeText(field.Name);
            return $"(CASE WHEN {text} IS NULL THEN NULL WHEN {text} ~ '[Zz]$' THEN 0 " +
                   $"WHEN {text} ~ '[+-][0-9]{{2}}:[0-9]{{2}}$' THEN " +
                   $"(CASE WHEN substring({text} from '([+-])[0-9]{{2}}:[0-9]{{2}}$') = '-' THEN -1 ELSE 1 END) * " +
                   $"(substring({text} from '[+-]([0-9]{{2}}):[0-9]{{2}}$')::integer * 60 + " +
                   $"substring({text} from '[+-][0-9]{{2}}:([0-9]{{2}})$')::integer) ELSE NULL END)";
        }

        if (ReadTotalOffsetMinutesLiteral(function.Arguments[0]) is { } literalMinutes)
        {
            return AddParameter(literalMinutes);
        }

        if (context.Fields.Count == 0)
        {
            var operand = TranslateExpression(function.Arguments[0], context);
            return $"(EXTRACT(TIMEZONE FROM {operand}) / 60)";
        }

        throw new ArgumentException("TOTALOFFSETMINUTES requires a timestamp-with-offset field or literal.");
    }

    private static int? ReadTotalOffsetMinutesLiteral(FilterExpression argument)
    {
        if (argument is Literal { Value: DateTimeOffset offset })
        {
            return (int)offset.Offset.TotalMinutes;
        }

        if (argument is Literal { Type: LiteralType.DateTime, Value: string text }
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return (int)parsed.Offset.TotalMinutes;
        }

        return null;
    }
}
