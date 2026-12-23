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

    private enum ParentStepStatus
    {
        Continue,
        Invalidated,
    }

    private readonly struct ParentStepResult
    {
        public ParentStepResult(BoundFlags addedBounds, ParentStepStatus status)
        {
            AddedBounds = addedBounds;
            Status = status;
        }

        public BoundFlags AddedBounds { get; }
        public ParentStepStatus Status { get; }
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

            var step = EvaluateParentStep(child, parent, query);
            bounds |= step.AddedBounds;
            if (bounds == BoundFlags.Both)
            {
                return true;
            }

            if (step.Status == ParentStepStatus.Invalidated)
            {
                return false;
            }
        }

        return bounds == BoundFlags.Both;
    }

    private static ParentStepResult EvaluateParentStep(SyntaxNode child, SyntaxNode parent, BoundsQuery query)
        => parent switch
        {
            BlockSyntax block when child is StatementSyntax statement
                => EvaluateStatementsStep(block.Statements, statement, query),
            SwitchSectionSyntax switchSection when child is StatementSyntax statement
                => EvaluateSwitchSectionStep(switchSection, statement, query),
            IfStatementSyntax ifStatement
                => EvaluateIfStep(child, ifStatement, query),
            ConditionalExpressionSyntax conditional
                => EvaluateConditionalStep(child, conditional, query),
            BinaryExpressionSyntax binary when child == binary.Right
                && (binary.IsKind(SyntaxKind.LogicalAndExpression) || binary.IsKind(SyntaxKind.LogicalOrExpression))
                => new ParentStepResult(
                    ExtractLogicalChainBounds(child, binary, query),
                    WritesToVariable(binary.Left, query.VariableName)
                        ? ParentStepStatus.Invalidated
                        : ParentStepStatus.Continue),
            SwitchExpressionArmSyntax arm when child == arm.Expression
                => new ParentStepResult(
                    ExtractSwitchArmBounds(arm, query),
                    arm.WhenClause is not null && WritesToVariable(arm.WhenClause.Condition, query.VariableName)
                        ? ParentStepStatus.Invalidated
                        : ParentStepStatus.Continue),
            _ => new ParentStepResult(
                BoundFlags.None,
                ParentInvalidatesOuterGuard(child, parent, query.VariableName)
                    ? ParentStepStatus.Invalidated
                    : ParentStepStatus.Continue),
        };

    private static ParentStepResult EvaluateStatementsStep(
        SyntaxList<StatementSyntax> statements,
        StatementSyntax currentStatement,
        BoundsQuery query)
    {
        var (statementBounds, invalidated) = ExtractPrecedingStatementsBounds(statements, currentStatement, query);
        return new ParentStepResult(
            statementBounds,
            invalidated ? ParentStepStatus.Invalidated : ParentStepStatus.Continue);
    }

    private static ParentStepResult EvaluateSwitchSectionStep(
        SwitchSectionSyntax switchSection,
        StatementSyntax currentStatement,
        BoundsQuery query)
    {
        var section = EvaluateStatementsStep(switchSection.Statements, currentStatement, query);
        var status = section.Status == ParentStepStatus.Invalidated
            || SwitchSectionLabelsWriteToVariable(switchSection.Labels, query.VariableName)
            ? ParentStepStatus.Invalidated
            : ParentStepStatus.Continue;
        return new ParentStepResult(section.AddedBounds, status);
    }

    private static ParentStepResult EvaluateIfStep(SyntaxNode child, IfStatementSyntax ifStatement, BoundsQuery query)
        => new(
            ExtractIfBounds(child, ifStatement, query),
            (child == ifStatement.Statement || child == ifStatement.Else)
                && WritesToVariable(ifStatement.Condition, query.VariableName)
                ? ParentStepStatus.Invalidated
                : ParentStepStatus.Continue);

    private static ParentStepResult EvaluateConditionalStep(
        SyntaxNode child,
        ConditionalExpressionSyntax conditional,
        BoundsQuery query)
        => new(
            ExtractConditionalBounds(child, conditional, query),
            (child == conditional.WhenTrue || child == conditional.WhenFalse)
                && WritesToVariable(conditional.Condition, query.VariableName)
                ? ParentStepStatus.Invalidated
                : ParentStepStatus.Continue);

    private static bool ParentInvalidatesOuterGuard(SyntaxNode child, SyntaxNode parent, string variableName)
        => parent switch
        {
            SwitchStatementSyntax switchStmt when child != switchStmt.Expression
                => WritesToVariable(switchStmt.Expression, variableName),
            SwitchExpressionSyntax switchExpr when child != switchExpr.GoverningExpression
                => WritesToVariable(switchExpr.GoverningExpression, variableName),
            ForStatementSyntax forStmt when IsInsideForLoopHeaderOrBody(child, forStmt)
                => LoopInvalidatesOuterGuard(forStmt, variableName),
            WhileStatementSyntax whileStmt when child == whileStmt.Statement || child == whileStmt.Condition
                => LoopInvalidatesOuterGuard(whileStmt, variableName),
            DoStatementSyntax doStmt when child == doStmt.Statement || child == doStmt.Condition
                => LoopInvalidatesOuterGuard(doStmt, variableName),
            ForEachStatementSyntax forEachStmt when child == forEachStmt.Statement
                => WritesToVariable(forEachStmt.Expression, variableName)
                    || WritesToVariable(forEachStmt.Statement, variableName),
            ForEachVariableStatementSyntax forEachVarStmt when child == forEachVarStmt.Statement
                => AssignmentTargetWritesToVariable(forEachVarStmt.Variable, variableName)
                    || WritesToVariable(forEachVarStmt.Expression, variableName)
                    || WritesToVariable(forEachVarStmt.Statement, variableName),
            UsingStatementSyntax usingStmt when child == usingStmt.Statement
                => (usingStmt.Expression is not null && WritesToVariable(usingStmt.Expression, variableName))
                    || (usingStmt.Declaration is not null && WritesToVariable(usingStmt.Declaration, variableName)),
            LockStatementSyntax lockStmt when child == lockStmt.Statement
                => WritesToVariable(lockStmt.Expression, variableName),
            FixedStatementSyntax fixedStmt when child == fixedStmt.Statement
                => WritesToVariable(fixedStmt.Declaration, variableName),
            CatchClauseSyntax catchClause when child == catchClause.Block
                => catchClause.Filter is not null && WritesToVariable(catchClause.Filter.FilterExpression, variableName),
            TryStatementSyntax tryStmt when child is CatchClauseSyntax || child == tryStmt.Finally
                => TryStatementInvalidatesOuterGuard(child, tryStmt, variableName),
            _ => false,
        };

    private static bool SwitchSectionLabelsWriteToVariable(SyntaxList<SwitchLabelSyntax> labels, string variableName)
    {
        foreach (var label in labels)
        {
            if (label is CasePatternSwitchLabelSyntax { WhenClause: { } whenClause }
                && WritesToVariable(whenClause.Condition, variableName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryStatementInvalidatesOuterGuard(SyntaxNode child, TryStatementSyntax tryStmt, string variableName)
    {
        if (WritesToVariable(tryStmt.Block, variableName))
        {
            return true;
        }

        foreach (var catchClause in tryStmt.Catches)
        {
            if (child is CatchClauseSyntax && catchClause.SpanStart >= child.SpanStart)
            {
                break;
            }

            if (catchClause.Filter is not null && WritesToVariable(catchClause.Filter.FilterExpression, variableName))
            {
                return true;
            }

            if (child == tryStmt.Finally && WritesToVariable(catchClause.Block, variableName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExecutionBoundary(SyntaxNode node)
        => node is LambdaExpressionSyntax
            or AnonymousMethodExpressionSyntax
            or LocalFunctionStatementSyntax
            or MethodDeclarationSyntax;

    private static bool IsInsideForLoopHeaderOrBody(SyntaxNode child, ForStatementSyntax forStmt)
        => child == forStmt.Statement
            || child == forStmt.Condition
            || (child is ExpressionSyntax expr && forStmt.Incrementors.Contains(expr));

    private static bool LoopInvalidatesOuterGuard(SyntaxNode node, string variableName)
        => node switch
        {
            ForStatementSyntax forStmt => (forStmt.Declaration is not null && WritesToVariable(forStmt.Declaration, variableName))
                || AnyExpressionWritesToVariable(forStmt.Initializers, variableName)
                || (forStmt.Condition is not null && WritesToVariable(forStmt.Condition, variableName))
                || AnyExpressionWritesToVariable(forStmt.Incrementors, variableName)
                || WritesToVariable(forStmt.Statement, variableName),
            WhileStatementSyntax whileStmt => WritesToVariable(whileStmt.Condition, variableName)
                || WritesToVariable(whileStmt.Statement, variableName),
            DoStatementSyntax doStmt => WritesToVariable(doStmt.Condition, variableName)
                || WritesToVariable(doStmt.Statement, variableName),
            _ => false,
        };

    private static bool AnyExpressionWritesToVariable(SeparatedSyntaxList<ExpressionSyntax> expressions, string variableName)
    {
        foreach (var expression in expressions)
        {
            if (WritesToVariable(expression, variableName))
            {
                return true;
            }
        }

        return false;
    }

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

    private static (BoundFlags Bounds, bool Invalidated) ExtractPrecedingStatementsBounds(
        SyntaxList<StatementSyntax> statements,
        StatementSyntax currentStatement,
        BoundsQuery query)
    {
        var bounds = BoundFlags.None;
        var invalidated = false;
        foreach (var statement in statements)
        {
            if (statement == currentStatement)
            {
                break;
            }

            if (statement is IfStatementSyntax ifStatement)
            {
                (bounds, invalidated) = UpdateBoundsForIfStatement(bounds, invalidated, ifStatement, query);
                continue;
            }

            if (WritesToVariable(statement, query.VariableName))
            {
                bounds = BoundFlags.None;
                invalidated = true;
            }
        }

        return (bounds, invalidated);
    }

    private static (BoundFlags Bounds, bool Invalidated) UpdateBoundsForIfStatement(
        BoundFlags current,
        bool invalidated,
        IfStatementSyntax ifStatement,
        BoundsQuery query)
    {
        if (AlwaysExits(ifStatement.Statement))
        {
            var condBounds = ExtractBounds(ifStatement.Condition, query, ConditionPolarity.ExpectFalse);
            if (WritesToVariable(ifStatement.Condition, query.VariableName) && condBounds != BoundFlags.Both)
            {
                return (condBounds, true);
            }

            current |= condBounds;
            if (ifStatement.Else is not null && WritesToVariable(ifStatement.Else.Statement, query.VariableName))
            {
                return (BoundFlags.None, true);
            }

            return (current, invalidated);
        }

        if (ifStatement.Else is not null && AlwaysExits(ifStatement.Else.Statement))
        {
            var condBounds = ExtractBounds(ifStatement.Condition, query, ConditionPolarity.ExpectTrue);
            if (WritesToVariable(ifStatement.Condition, query.VariableName) && condBounds != BoundFlags.Both)
            {
                return (condBounds, true);
            }

            current |= condBounds;
            return WritesToVariable(ifStatement.Statement, query.VariableName)
                ? (BoundFlags.None, true)
                : (current, invalidated);
        }

        return WritesToVariable(ifStatement, query.VariableName)
            ? (BoundFlags.None, true)
            : (current, invalidated);
    }

    private static bool WritesToVariable(SyntaxNode root, string variableName)
    {
        if (NodeDirectlyWritesToVariable(root, variableName))
        {
            return true;
        }

        foreach (var node in root.DescendantNodes())
        {
            if (NodeDirectlyWritesToVariable(node, variableName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool NodeDirectlyWritesToVariable(SyntaxNode node, string variableName)
    {
        if (node is AssignmentExpressionSyntax assignment && AssignmentTargetWritesToVariable(assignment.Left, variableName))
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

        if (node is RefExpressionSyntax refExpression && IsVariable(refExpression.Expression, variableName))
        {
            return true;
        }

        return node is ArgumentSyntax argument
            && (argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword))
            && IsVariable(argument.Expression, variableName);
    }

    internal static bool AssignmentTargetWritesToVariable(ExpressionSyntax target, string variableName)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(target);
        if (IsVariable(unwrapped, variableName))
        {
            return true;
        }

        if (unwrapped is TupleExpressionSyntax tuple)
        {
            foreach (var argument in tuple.Arguments)
            {
                if (AssignmentTargetWritesToVariable(argument.Expression, variableName))
                {
                    return true;
                }
            }
        }

        return unwrapped is DeclarationExpressionSyntax declaration
            && DesignationWritesToVariable(declaration.Designation, variableName);
    }

    private static bool DesignationWritesToVariable(VariableDesignationSyntax designation, string variableName)
    {
        switch (designation)
        {
            case SingleVariableDesignationSyntax single:
                return string.Equals(single.Identifier.ValueText, variableName, StringComparison.Ordinal);

            case ParenthesizedVariableDesignationSyntax parenthesized:
                foreach (var child in parenthesized.Variables)
                {
                    if (DesignationWritesToVariable(child, variableName))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool IsVariable(ExpressionSyntax expression, string variableName)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(expression);
        return unwrapped is IdentifierNameSyntax id
            && string.Equals(id.Identifier.ValueText, variableName, StringComparison.Ordinal);
    }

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
                var andRightBounds = ExtractBounds(binary.Right, query, ConditionPolarity.ExpectTrue);
                return WritesToVariable(binary.Right, query.VariableName)
                    ? andRightBounds
                    : ExtractBounds(binary.Left, query, ConditionPolarity.ExpectTrue) | andRightBounds;

            case BinaryExpressionSyntax binary when polarity == ConditionPolarity.ExpectFalse && binary.IsKind(SyntaxKind.LogicalOrExpression):
                var orRightBounds = ExtractBounds(binary.Right, query, ConditionPolarity.ExpectFalse);
                return WritesToVariable(binary.Right, query.VariableName)
                    ? orRightBounds
                    : ExtractBounds(binary.Left, query, ConditionPolarity.ExpectFalse) | orRightBounds;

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
