// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.Db.Snowflake.Features.FeatureStore.Services;
using Honua.Db.Snowflake.Queries.Filters;

namespace Honua.Db.Snowflake.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class SnowflakeSqlDialectTests
{
    [Fact]
    public void Dialect_ReportsSnowflakeNameAndPositionalPrefix()
    {
        var dialect = SnowflakeSqlDialect.Instance;

        Assert.Equal("snowflake", dialect.Name);
        Assert.Equal("?", dialect.ParameterPrefix);
    }

    [Fact]
    public void QuoteIdentifier_DoubleQuotesAndPreservesCase()
    {
        var dialect = SnowflakeSqlDialect.Instance;

        Assert.Equal("\"PARCELS\"", dialect.QuoteIdentifier("PARCELS"));
        Assert.Equal("\"parcels\"", dialect.QuoteIdentifier("parcels"));
    }

    [Fact]
    public void QuoteIdentifier_EmptyOrWhitespace_Throws()
    {
        var dialect = SnowflakeSqlDialect.Instance;

        Assert.Throws<ArgumentException>(() => dialect.QuoteIdentifier(""));
        Assert.Throws<ArgumentException>(() => dialect.QuoteIdentifier("   "));
    }

    [Fact]
    public void QuoteLiteral_EscapesSingleQuotes()
    {
#pragma warning disable CA1859 // Use concrete type — intentional: verifying interface dispatch
        ISqlDialect dialect = SnowflakeSqlDialect.Instance;
#pragma warning restore CA1859

        Assert.Equal("'O''Brien'", dialect.QuoteLiteral("O'Brien"));
        Assert.Equal("'foo\\\\'", dialect.QuoteLiteral(@"foo\"));
        Assert.Equal("'a\\\\''b'", dialect.QuoteLiteral(@"a\'b"));
        Assert.Throws<ArgumentException>(() => dialect.QuoteLiteral("bad\0val"));
    }

    [Theory]
    [InlineData("OBJECTID", true)]
    [InlineData("_internal", true)]
    [InlineData("col_1", true)]
    [InlineData("1col", false)]
    [InlineData("col; DROP", false)]
    [InlineData("col-name", false)]
    [InlineData("OBJECTID\n", false)]
    [InlineData("OBJECTID\r\n", false)]
    [InlineData("", false)]
    public void Identifier_IsValid_MatchesAllowList(string value, bool expected)
    {
        Assert.Equal(expected, SnowflakeIdentifier.IsValid(value));
    }

    [Fact]
    public void Identifier_EnsureValid_RejectsInjection()
    {
        Assert.Throws<ArgumentException>(() => SnowflakeIdentifier.EnsureValid("x\"; DROP TABLE y", "column"));
    }
}
