// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing.Execution.Expressions;

internal sealed class ExpressionParser(IReadOnlyList<ExpressionToken> tokens)
{
    private int _position;
    private int _depth;

    public ExpressionNode ParseExpression() => ParseTernary();

    public void ExpectEnd()
    {
        if (Current.Kind != ExpressionTokenKind.End)
        {
            throw new ExpressionParseException(
                $"unexpected trailing token '{Current.Text}' after a complete expression");
        }
    }

    private ExpressionToken Current => tokens[_position];

    private ExpressionToken Advance() => tokens[_position++];

    private bool Match(ExpressionTokenKind kind)
    {
        if (Current.Kind == kind)
        {
            _position++;
            return true;
        }

        return false;
    }

    private void Expect(ExpressionTokenKind kind, string what)
    {
        if (!Match(kind))
        {
            throw new ExpressionParseException($"expected {what} but found '{Current.Text}'");
        }
    }

    private void EnterDepth()
    {
        if (++_depth > ExpressionEngine.MaxDepth)
        {
            throw new ExpressionParseException(
                $"expression nesting exceeds the maximum depth of {ExpressionEngine.MaxDepth}");
        }
    }

    private void ExitDepth(int count = 1) => _depth -= count;

    private ExpressionNode ParseTernary()
    {
        var condition = ParseLogicalOr();
        if (Match(ExpressionTokenKind.Question))
        {
            EnterDepth();
            var whenTrue = ParseExpression();
            Expect(ExpressionTokenKind.Colon, "':' in a ternary expression");
            var whenFalse = ParseExpression();
            ExitDepth();
            return new ConditionalNode(condition, whenTrue, whenFalse);
        }

        return condition;
    }

    private ExpressionNode ParseLogicalOr()
    {
        var node = ParseLogicalAnd();
        var chainDepth = 0;
        while (Current.Kind == ExpressionTokenKind.OrOr)
        {
            Advance();
            EnterDepth();
            chainDepth++;
            node = new BinaryNode(ExpressionTokenKind.OrOr, node, ParseLogicalAnd());
        }

        ExitDepth(chainDepth);
        return node;
    }

    private ExpressionNode ParseLogicalAnd()
    {
        var node = ParseEquality();
        var chainDepth = 0;
        while (Current.Kind == ExpressionTokenKind.AndAnd)
        {
            Advance();
            EnterDepth();
            chainDepth++;
            node = new BinaryNode(ExpressionTokenKind.AndAnd, node, ParseEquality());
        }

        ExitDepth(chainDepth);
        return node;
    }

    private ExpressionNode ParseEquality()
    {
        var node = ParseComparison();
        var chainDepth = 0;
        while (Current.Kind is ExpressionTokenKind.EqualEqual or ExpressionTokenKind.NotEqual)
        {
            var op = Advance().Kind;
            EnterDepth();
            chainDepth++;
            node = new BinaryNode(op, node, ParseComparison());
        }

        ExitDepth(chainDepth);
        return node;
    }

    private ExpressionNode ParseComparison()
    {
        var node = ParseAdditive();
        var chainDepth = 0;
        while (Current.Kind is ExpressionTokenKind.LessThan or ExpressionTokenKind.LessEqual
               or ExpressionTokenKind.GreaterThan or ExpressionTokenKind.GreaterEqual)
        {
            var op = Advance().Kind;
            EnterDepth();
            chainDepth++;
            node = new BinaryNode(op, node, ParseAdditive());
        }

        ExitDepth(chainDepth);
        return node;
    }

    private ExpressionNode ParseAdditive()
    {
        var node = ParseMultiplicative();
        var chainDepth = 0;
        while (Current.Kind is ExpressionTokenKind.Plus or ExpressionTokenKind.Minus)
        {
            var op = Advance().Kind;
            EnterDepth();
            chainDepth++;
            node = new BinaryNode(op, node, ParseMultiplicative());
        }

        ExitDepth(chainDepth);
        return node;
    }

    private ExpressionNode ParseMultiplicative()
    {
        var node = ParseUnary();
        var chainDepth = 0;
        while (Current.Kind is ExpressionTokenKind.Star or ExpressionTokenKind.Slash or ExpressionTokenKind.Percent)
        {
            var op = Advance().Kind;
            EnterDepth();
            chainDepth++;
            node = new BinaryNode(op, node, ParseUnary());
        }

        ExitDepth(chainDepth);
        return node;
    }

    private ExpressionNode ParseUnary()
    {
        if (Current.Kind is ExpressionTokenKind.Minus or ExpressionTokenKind.Not)
        {
            var op = Advance().Kind;
            EnterDepth();
            var operand = ParseUnary();
            ExitDepth();
            return new UnaryNode(op, operand);
        }

        return ParsePrimary();
    }

    private ExpressionNode ParsePrimary()
    {
        var token = Current;
        switch (token.Kind)
        {
            case ExpressionTokenKind.Number:
                Advance();
                return new LiteralNode(token.Number);
            case ExpressionTokenKind.String:
                Advance();
                return new LiteralNode(token.Text);
            case ExpressionTokenKind.True:
                Advance();
                return new LiteralNode(true);
            case ExpressionTokenKind.False:
                Advance();
                return new LiteralNode(false);
            case ExpressionTokenKind.Null:
                Advance();
                return new LiteralNode(null);
            case ExpressionTokenKind.LeftParen:
                Advance();
                EnterDepth();
                var inner = ParseExpression();
                ExitDepth();
                Expect(ExpressionTokenKind.RightParen, "')'");
                return inner;
            case ExpressionTokenKind.Identifier:
                return ParseIdentifierOrCall();
            default:
                throw new ExpressionParseException(
                    $"unexpected token '{token.Text}' where a value was expected");
        }
    }

    private ExpressionNode ParseIdentifierOrCall()
    {
        var name = Advance().Text;
        if (!Match(ExpressionTokenKind.LeftParen))
        {
            // Bare identifier -> field reference.
            return new FieldNode(name);
        }

        var arguments = new List<ExpressionNode>();
        if (Current.Kind != ExpressionTokenKind.RightParen)
        {
            EnterDepth();
            arguments.Add(ParseExpression());
            while (Match(ExpressionTokenKind.Comma))
            {
                arguments.Add(ParseExpression());
            }

            ExitDepth();
        }

        Expect(ExpressionTokenKind.RightParen, "')' to close the function call");

        if (!ExpressionFunctions.IsKnown(name, out var lowered))
        {
            throw new ExpressionParseException(
                $"unknown function '{name}'. Allowed functions: {ExpressionFunctions.AllowedFunctionList}");
        }

        ExpressionFunctions.ValidateArity(lowered, arguments.Count);
        return new FunctionNode(lowered, arguments);
    }
}
