// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.Db.Snowflake.Features.FeatureStore.Services;

namespace Honua.Db.Snowflake.Queries.Filters;

internal sealed class SnowflakeSqlDialect : ISqlDialect
{
    public static readonly SnowflakeSqlDialect Instance = new();

    public string Name => "snowflake";

    public string ParameterPrefix => "?";

    public string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier must not be empty or whitespace.", nameof(identifier));
        }

        return SnowflakeIdentifier.Quote(identifier);
    }

    public string QuoteLiteral(string literal)
    {
        ArgumentNullException.ThrowIfNull(literal);
        if (literal.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("String literal must not contain NUL characters.", nameof(literal));
        }

        var escaped = literal
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "''", StringComparison.Ordinal);
        return "'" + escaped + "'";
    }
}
