// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Queries;

public sealed class Cql2SecurityRefusalTests
{
    [UnitTheory]
    [SecurityTest("Ensures CQL2 text parser rejects stacked SQL statement and UNION injection payloads.")]
    [InlineData("name = 'a'; DROP TABLE layers; --")]
    [InlineData("name = 'a' UNION SELECT * FROM pg_shadow")]
    [InlineData("name = 'a'; DELETE FROM layers")]
    [InlineData("1=1; SELECT pg_sleep(5)")]
    public void Cql2Parser_SqlInjectionPayloads_ThrowsArgumentException(string payload)
    {
        var parser = new Cql2Parser();

        var act = () => parser.Parse(payload);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    [SecurityTest("Ensures deeply nested CQL2 text expressions are rejected before exhausting the stack.")]
    public void Cql2Parser_DeeplyNestedParentheses_ThrowsArgumentException()
    {
        const int depth = 120;
        var expression = new string('(', depth) + "name = 'ok'" + new string(')', depth);
        var parser = new Cql2Parser();

        var act = () => parser.Parse(expression);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.InnerException.Should().NotBeNull();
        thrown.InnerException!.Message.Should().ContainEquivalentOf("depth");
    }

    [UnitTest]
    [SecurityTest("Ensures deeply nested CQL2-JSON boolean expressions are rejected before exhausting the stack.")]
    public void Cql2JsonParser_DeeplyNestedNotExpressions_ThrowsArgumentException()
    {
        const int depth = 120;
        var builder = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            builder.Append("""{"op":"not","args":[""");
        }

        builder.Append("""{"op":"=","args":[{"property":"name"},"ok"]}""");
        for (var i = 0; i < depth; i++)
        {
            builder.Append("]}");
        }

        var parser = new Cql2JsonParser();

        var act = () => parser.Parse(builder.ToString());

        act.Should().Throw<ArgumentException>()
            .WithMessage("*depth*");
    }

    [UnitTest]
    [SecurityTest("Ensures InMemoryFilterEvaluator treats deeply nested ASTs as exceeding max depth.")]
    public void InMemoryFilterEvaluator_DeeplyNestedExpression_ExceedsMaxDepth()
    {
        FilterExpression expr = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Equal,
            new Literal("ok", LiteralType.Text));
        for (var i = 0; i < 120; i++)
        {
            expr = new UnaryExpression(UnaryOperator.Not, expr);
        }

        InMemoryFilterEvaluator.ExceedsMaxDepth(expr).Should().BeTrue();
    }
}
