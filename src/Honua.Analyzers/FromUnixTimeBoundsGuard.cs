// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class FromUnixTimeBoundsGuard
{
    [Flags]
    private enum BoundFlags
    {
        None = 0,
        Lower = 1,
        Upper = 2,
        Both = Lower | Upper,
    }

    private enum BoundDirection
    {
        GreaterThan,
        GreaterThanOrEqual,
        LessThan,
        LessThanOrEqual,
    }

    private readonly struct BoundCheck
    {
        public BoundCheck(BoundDirection direction, ConditionPolarity polarity)
        {
            Direction = direction;
            Polarity = polarity;
        }

        public BoundDirection Direction { get; }
        public ConditionPolarity Polarity { get; }
    }

    private sealed class BoundsQuery
    {
        public BoundsQuery(string variableName, EpochUnit unit, SyntaxNodeAnalysisContext analysisContext)
        {
            VariableName = variableName;
            Unit = unit;
            AnalysisContext = analysisContext;
        }

        public string VariableName { get; }
        public EpochUnit Unit { get; }
        public SyntaxNodeAnalysisContext AnalysisContext { get; }
    }

    public static bool HasBothBoundsGuard(EpochCallContext request, string variableName)
    {
        var query = new BoundsQuery(variableName, request.Unit, request.AnalysisContext);
        var bounds = BoundFlags.None;

        for (SyntaxNode? child = request.Invocation, parent = request.Invocation.Parent;
            parent is not null;
            child = parent, parent = parent.Parent)
        {
            if (IsExecutionBoundary(parent))
            {
                return bounds == BoundFlags.Both;
            }

            bounds |= ExtractParentBounds(child, parent, query);
            if (bounds == BoundFlags.Both)
            {
                return true;
            }
        }

        return bounds == BoundFlags.Both;
    }

    private static bool IsExecutionBoundary(SyntaxNode node)
        => node is LambdaExpressionSyntax
            or AnonymousMethodExpressionSyntax
            or LocalFunctionStatementSyntax
            or MethodDeclarationSyntax;

    private static BoundFlags ExtractParentBounds(SyntaxNode child, SyntaxNode parent, BoundsQuery query)
        => parent switch
        {
            IfStatementSyntax ifStatement => ExtractIfBounds(child, ifStatement, query),
            ConditionalExpressionSyntax conditional => ExtractConditionalBounds(child, conditional, query),
            BinaryExpressionSyntax binary => ExtractLogicalChainBounds(child, binary, query),
            SwitchExpressionArmSyntax arm when child == arm.Expression => ExtractSwitchArmBounds(arm, query),
            BlockSyntax block when child is StatementSyntax statement => ExtractPrecedingGuardBounds(block, statement, query),
            _ => BoundFlags.None,
        };

    private static BoundFlags ExtractIfBounds(SyntaxNode child, IfStatementSyntax ifStatement, BoundsQuery query)
    {
        if (child == ifStatement.Statement)
        {
            return ExtractBounds(ifStatement.Condition, query, ConditionPolarity.ExpectTrue);
        }

        return child == ifStatement.Else
            ? ExtractBounds(ifStatement.Condition, query, ConditionPolarity.ExpectFalse)
            : BoundFlags.None;
    }

    private static BoundFlags ExtractConditionalBounds(SyntaxNode child, ConditionalExpressionSyntax conditional, BoundsQuery query)
    {
        if (child == conditional.WhenTrue)
        {
            return ExtractBounds(conditional.Condition, query, ConditionPolarity.ExpectTrue);
        }

        return child == conditional.WhenFalse
            ? ExtractBounds(conditional.Condition, query, ConditionPolarity.ExpectFalse)
            : BoundFlags.None;
    }

    private static BoundFlags ExtractLogicalChainBounds(SyntaxNode child, BinaryExpressionSyntax binary, BoundsQuery query)
    {
        if (binary.IsKind(SyntaxKind.LogicalAndExpression) && child == binary.Right)
        {
            return ExtractBounds(binary.Left, query, ConditionPolarity.ExpectTrue);
        }

        return binary.IsKind(SyntaxKind.LogicalOrExpression) && child == binary.Right
            ? ExtractBounds(binary.Left, query, ConditionPolarity.ExpectFalse)
            : BoundFlags.None;
    }

    private static BoundFlags ExtractSwitchArmBounds(SwitchExpressionArmSyntax arm, BoundsQuery query)
    {
        var bounds = BoundFlags.None;
        if (PatternBindsIdentifier(arm.Pattern, query.VariableName))
        {
            bounds |= ExtractPatternBounds(arm.Pattern, query, ConditionPolarity.ExpectTrue);
        }

        if (arm.WhenClause is not null)
        {
            bounds |= ExtractBounds(arm.WhenClause.Condition, query, ConditionPolarity.ExpectTrue);
        }

        return bounds;
    }

    private static BoundFlags ExtractPrecedingGuardBounds(
        BlockSyntax block,
        StatementSyntax currentStatement,
        BoundsQuery query)
    {
        var bounds = BoundFlags.None;
        foreach (var statement in block.Statements)
        {
            if (statement == currentStatement)
            {
                break;
            }

            if (statement is IfStatementSyntax ifStatement)
            {
                bounds = UpdateBoundsForIfStatement(bounds, ifStatement, query);
                continue;
            }

            if (WritesToVariable(statement, query.VariableName))
            {
                bounds = BoundFlags.None;
            }
        }

        return bounds;
    }

    private static BoundFlags UpdateBoundsForIfStatement(
        BoundFlags current,
        IfStatementSyntax ifStatement,
        BoundsQuery query)
    {
        if (AlwaysExits(ifStatement.Statement))
        {
            current |= ExtractBounds(ifStatement.Condition, query, ConditionPolarity.ExpectFalse);
            if (ifStatement.Else is not null && WritesToVariable(ifStatement.Else.Statement, query.VariableName))
            {
                return BoundFlags.None;
            }

            return current;
        }

        if (ifStatement.Else is not null && AlwaysExits(ifStatement.Else.Statement))
        {
            current |= ExtractBounds(ifStatement.Condition, query, ConditionPolarity.ExpectTrue);
            return WritesToVariable(ifStatement.Statement, query.VariableName) ? BoundFlags.None : current;
        }

        return WritesToVariable(ifStatement, query.VariableName) ? BoundFlags.None : current;
    }

    private static bool WritesToVariable(SyntaxNode statement, string variableName)
    {
        foreach (var node in statement.DescendantNodes())
        {
            if (node is AssignmentExpressionSyntax assignment && IsVariable(assignment.Left, variableName))
            {
                return true;
            }

            if (node is PrefixUnaryExpressionSyntax prefix
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                && IsVariable(prefix.Operand, variableName))
            {
                return true;
            }

            if (node is PostfixUnaryExpressionSyntax postfix
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                && IsVariable(postfix.Operand, variableName))
            {
                return true;
            }

            if (node is ArgumentSyntax argument
                && (argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword))
                && IsVariable(argument.Expression, variableName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVariable(ExpressionSyntax expression, string variableName)
        => string.Equals(UncheckedFromUnixTimeAnalyzer.ExtractIdentifierName(expression), variableName, StringComparison.Ordinal);

    private static bool AlwaysExits(StatementSyntax statement)
        => statement switch
        {
            ReturnStatementSyntax or ThrowStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax or GotoStatementSyntax => true,
            BlockSyntax block => block.Statements.Count > 0 && AlwaysExits(block.Statements[block.Statements.Count - 1]),
            _ => false,
        };

    private static BoundFlags ExtractBounds(ExpressionSyntax expression, BoundsQuery query, ConditionPolarity polarity)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(expression);
        switch (unwrapped)
        {
            case PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.LogicalNotExpression):
                return ExtractBounds(unary.Operand, query, Flip(polarity));

            case BinaryExpressionSyntax binary when polarity == ConditionPolarity.ExpectTrue && binary.IsKind(SyntaxKind.LogicalAndExpression):
                return ExtractBounds(binary.Left, query, ConditionPolarity.ExpectTrue)
                    | ExtractBounds(binary.Right, query, ConditionPolarity.ExpectTrue);

            case BinaryExpressionSyntax binary when polarity == ConditionPolarity.ExpectFalse && binary.IsKind(SyntaxKind.LogicalOrExpression):
                return ExtractBounds(binary.Left, query, ConditionPolarity.ExpectFalse)
                    | ExtractBounds(binary.Right, query, ConditionPolarity.ExpectFalse);

            case IsPatternExpressionSyntax isPattern when IsVariable(isPattern.Expression, query.VariableName):
                return ExtractPatternBounds(isPattern.Pattern, query, polarity);

            case BinaryExpressionSyntax comparison when TryToDirection(comparison.Kind()) is { } direction:
                return ExtractComparisonBounds(comparison, new BoundCheck(direction, polarity), query);

            default:
                return BoundFlags.None;
        }
    }

    private static BoundFlags ExtractComparisonBounds(
        BinaryExpressionSyntax comparison,
        BoundCheck check,
        BoundsQuery query)
    {
        if (IsVariable(comparison.Left, query.VariableName))
        {
            return EvaluateBound(check, comparison.Right, query);
        }

        if (IsVariable(comparison.Right, query.VariableName))
        {
            var flipped = new BoundCheck(FlipDirection(check.Direction), check.Polarity);
            return EvaluateBound(flipped, comparison.Left, query);
        }

        return BoundFlags.None;
    }

    private static BoundFlags ExtractPatternBounds(PatternSyntax pattern, BoundsQuery query, ConditionPolarity polarity)
    {
        switch (pattern)
        {
            case ParenthesizedPatternSyntax paren:
                return ExtractPatternBounds(paren.Pattern, query, polarity);

            case UnaryPatternSyntax notPattern when notPattern.IsKind(SyntaxKind.NotPattern):
                return ExtractPatternBounds(notPattern.Pattern, query, Flip(polarity));

            case BinaryPatternSyntax andPattern when polarity == ConditionPolarity.ExpectTrue && andPattern.IsKind(SyntaxKind.AndPattern):
                return ExtractPatternBounds(andPattern.Left, query, ConditionPolarity.ExpectTrue)
                    | ExtractPatternBounds(andPattern.Right, query, ConditionPolarity.ExpectTrue);

            case BinaryPatternSyntax orPattern when polarity == ConditionPolarity.ExpectFalse && orPattern.IsKind(SyntaxKind.OrPattern):
                return ExtractPatternBounds(orPattern.Left, query, ConditionPolarity.ExpectFalse)
                    | ExtractPatternBounds(orPattern.Right, query, ConditionPolarity.ExpectFalse);

            case RelationalPatternSyntax relational when TryToTokenDirection(relational.OperatorToken.Kind()) is { } direction:
                return EvaluateBound(new BoundCheck(direction, polarity), relational.Expression, query);

            default:
                return BoundFlags.None;
        }
    }

    private static BoundFlags EvaluateBound(
        BoundCheck check,
        ExpressionSyntax thresholdExpression,
        BoundsQuery query)
    {
        if (FromUnixTimeThresholdResolver.TryResolve(thresholdExpression, query.Unit, query.AnalysisContext) is not { } threshold)
        {
            return BoundFlags.None;
        }

        var effective = check.Polarity == ConditionPolarity.ExpectTrue
            ? check.Direction
            : NegateDirection(check.Direction);
        var (min, max) = UncheckedFromUnixTimeAnalyzer.GetRange(query.Unit);
        return effective switch
        {
            BoundDirection.GreaterThanOrEqual when threshold >= min => BoundFlags.Lower,
            BoundDirection.GreaterThan when threshold >= min - 1 => BoundFlags.Lower,
            BoundDirection.LessThanOrEqual when threshold <= max => BoundFlags.Upper,
            BoundDirection.LessThan when threshold <= max + 1 => BoundFlags.Upper,
            _ => BoundFlags.None,
        };
    }

    private static bool PatternBindsIdentifier(PatternSyntax pattern, string variableName)
        => pattern switch
        {
            ParenthesizedPatternSyntax paren => PatternBindsIdentifier(paren.Pattern, variableName),
            DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax id }
                => string.Equals(id.Identifier.ValueText, variableName, StringComparison.Ordinal),
            VarPatternSyntax { Designation: SingleVariableDesignationSyntax id }
                => string.Equals(id.Identifier.ValueText, variableName, StringComparison.Ordinal),
            BinaryPatternSyntax binary when binary.IsKind(SyntaxKind.AndPattern)
                => PatternBindsIdentifier(binary.Left, variableName) || PatternBindsIdentifier(binary.Right, variableName),
            _ => false,
        };

    private static ConditionPolarity Flip(ConditionPolarity polarity)
        => polarity == ConditionPolarity.ExpectTrue ? ConditionPolarity.ExpectFalse : ConditionPolarity.ExpectTrue;

    private static BoundDirection? TryToDirection(SyntaxKind kind)
        => kind switch
        {
            SyntaxKind.GreaterThanExpression => BoundDirection.GreaterThan,
            SyntaxKind.GreaterThanOrEqualExpression => BoundDirection.GreaterThanOrEqual,
            SyntaxKind.LessThanExpression => BoundDirection.LessThan,
            SyntaxKind.LessThanOrEqualExpression => BoundDirection.LessThanOrEqual,
            _ => null,
        };

    private static BoundDirection? TryToTokenDirection(SyntaxKind tokenKind)
        => tokenKind switch
        {
            SyntaxKind.GreaterThanToken => BoundDirection.GreaterThan,
            SyntaxKind.GreaterThanEqualsToken => BoundDirection.GreaterThanOrEqual,
            SyntaxKind.LessThanToken => BoundDirection.LessThan,
            SyntaxKind.LessThanEqualsToken => BoundDirection.LessThanOrEqual,
            _ => null,
        };

    private static BoundDirection FlipDirection(BoundDirection direction)
        => direction switch
        {
            BoundDirection.GreaterThan => BoundDirection.LessThan,
            BoundDirection.GreaterThanOrEqual => BoundDirection.LessThanOrEqual,
            BoundDirection.LessThan => BoundDirection.GreaterThan,
            BoundDirection.LessThanOrEqual => BoundDirection.GreaterThanOrEqual,
            _ => direction,
        };

    private static BoundDirection NegateDirection(BoundDirection direction)
        => direction switch
        {
            BoundDirection.GreaterThan => BoundDirection.LessThanOrEqual,
            BoundDirection.GreaterThanOrEqual => BoundDirection.LessThan,
            BoundDirection.LessThan => BoundDirection.GreaterThanOrEqual,
            BoundDirection.LessThanOrEqual => BoundDirection.GreaterThan,
            _ => direction,
        };
}
