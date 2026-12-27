// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters;

// Identifier quoting is the injection boundary for the callers that cannot bind a parameter.
public interface ISqlDialect
{
    string Name { get; }

    string ParameterPrefix { get; }

    string QuoteIdentifier(string identifier);

    // Dialects that treat backslash as an escape character inside single-quoted literals must override this method.
    string QuoteLiteral(string literal)
    {
        ArgumentNullException.ThrowIfNull(literal);
        if (literal.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("String literal must not contain NUL characters.", nameof(literal));
        }

        return "'" + literal.Replace("'", "''", StringComparison.Ordinal) + "'";
    }
}
