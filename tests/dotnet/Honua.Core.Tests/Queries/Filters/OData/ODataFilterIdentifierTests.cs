// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.OData;

namespace Honua.Core.Tests.Queries.Filters.OData;

[Trait("Tier", "Fast")]
public sealed class ODataFilterIdentifierTests
{
    private readonly ODataFilterParser _parser = new();

    [Theory]
    [InlineData("\u0928\u093e\u092e")]
    [InlineData("e\u0301")]
    [InlineData("\U00010400")]
    [InlineData("\U00020000/\U00010400")]
    public void Parse_UnicodeIdentifiersWithCombiningMarksAndSupplementaryRunes_Succeeds(string identifier)
    {
        var binary = _parser.Parse($"{identifier} eq 'x'").Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be(identifier);
    }
}
