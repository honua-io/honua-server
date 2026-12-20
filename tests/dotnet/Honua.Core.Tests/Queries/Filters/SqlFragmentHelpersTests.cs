// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Queries.Filters;

public sealed class SqlFragmentHelpersTests
{
    [UnitTest]
    public void RenumberSqlFragmentParameters_SingleQuotedLiteralWithAtP_PreservesLiteralAndRenumbersPlaceholder()
    {
        var result = SqlFragmentHelpers.RenumberSqlFragmentParameters(
            "\"attributes\" ->> 'ref_@p0' = @p0 AND \"attributes\" ->> 'code' = @p1",
            offset: 3);

        result.Should().Be("\"attributes\" ->> 'ref_@p0' = @p3 AND \"attributes\" ->> 'code' = @p4");
    }

    [UnitTest]
    public void RenumberSqlFragmentParameters_SingleQuotedLiteralWithDollar_PreservesLiteralAndRenumbersPlaceholder()
    {
        var result = SqlFragmentHelpers.RenumberSqlFragmentParameters(
            "\"attributes\" ->> 'price_$1' = $1",
            offset: 2);

        result.Should().Be("\"attributes\" ->> 'price_$1' = $3");
    }

    [UnitTest]
    public void RenumberSqlFragmentParameters_DoubleQuotedIdentifierWithTokens_PreservesIdentifier()
    {
        var result = SqlFragmentHelpers.RenumberSqlFragmentParameters(
            "\"col_@p0_$1\" = @p0",
            offset: 4);

        result.Should().Be("\"col_@p0_$1\" = @p4");
    }

    [UnitTest]
    public void RenumberSqlFragmentParameters_EscapedSingleQuotesAroundToken_PreservesLiteral()
    {
        var result = SqlFragmentHelpers.RenumberSqlFragmentParameters(
            "\"attributes\" ->> 'it''s_@p0' = @p0",
            offset: 5);

        result.Should().Be("\"attributes\" ->> 'it''s_@p0' = @p5");
    }

    [UnitTest]
    public void RenumberSqlFragmentParameters_QuotedOversizedDigits_DoesNotThrowOverflowException()
    {
        var sql = "\"attributes\" ->> 'id_@p99999999999999' = @p0";

        var result = SqlFragmentHelpers.RenumberSqlFragmentParameters(sql, offset: 1);

        result.Should().Be("\"attributes\" ->> 'id_@p99999999999999' = @p1");
    }

    [UnitTest]
    public void CombineSqlFilters_RightFilterWithQuotedKeyContainingAtP_PreservesKeyAndParameters()
    {
        var left = new SqlFragment("\"attributes\" ->> 'tenant' = @p0", ["acme"]);
        var right = new SqlFragment("\"attributes\" ->> 'ref_@p0' = @p0", ["v1"]);

        var combined = SqlFragmentHelpers.CombineSqlFilters(left, right);

        combined.Should().NotBeNull();
        combined!.Sql.Should().Be("(\"attributes\" ->> 'tenant' = @p0) AND (\"attributes\" ->> 'ref_@p0' = @p1)");
        combined.Parameters.Should().Equal("acme", "v1");
    }
}
