// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class UnsafeCommandTextFormattingAnalysis
{
    private static readonly ImmutableHashSet<string> StringBuilderMutationMethods =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "Append",
            "AppendLine",
            "AppendFormat",
            "AppendJoin",
            "Insert",
            "Replace");

    private static readonly ImmutableHashSet<string> StructuralIntParameterNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "capacity",
            "maxCapacity",
            "startIndex",
            "length",
            "count",
            "repeatCount",
            "index");

    private readonly struct FormattingCall
    {
        public FormattingCall(
            InvocationExpressionSyntax invocation,
            IMethodSymbol method,
            UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind kind)
        {
            Invocation = invocation;
            Method = method;
            Kind = kind;
        }

        public InvocationExpressionSyntax Invocation { get; }
        public IMethodSymbol Method { get; }
        public UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind Kind { get; }
    }

    internal static void InspectInvocationSql(
        InvocationExpressionSyntax invocation,
        UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state,
        UnsafeCommandTextInterpolationAnalyzer.OperandPolicy policy)
    {
        if (state.Context.SemanticModel.GetSymbolInfo(invocation, state.Context.CancellationToken).Symbol is IMethodSymbol method)
        {
            if (IsStringBuilderToString(method)
                && invocation.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                InspectStringBuilderExpression(memberAccess.Expression, state);
                return;
            }

            var kind = ClassifyFormattingInvocation(method);
            if (kind != UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.None)
            {
                InspectFormattingArguments(new FormattingCall(invocation, method, kind), state);
                return;
            }
        }

        UnsafeCommandTextInterpolationAnalyzer.FlagIfUnsafeOperand(invocation, state, policy);
    }

    private static void InspectFormattingArguments(FormattingCall call, UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state)
    {
        var skipFormatProvider = call.Kind is UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.Format or UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.FormatWithInitialBuffer;
        var hasCharSpan = call.Kind == UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.FormatWithInitialBuffer && IsCharSpanParameter(call.Method);
        for (var i = 0; i < call.Invocation.ArgumentList.Arguments.Count; i++)
        {
            var arg = call.Invocation.ArgumentList.Arguments[i];
            var parameter = ResolveParameter(arg, i, call.Method);
            if (skipFormatProvider && parameter?.Ordinal == 0 && IsFormatProviderType(parameter.Type))
            {
                continue;
            }

            if (hasCharSpan && parameter?.Ordinal == 1)
            {
                continue;
            }

            UnsafeCommandTextInterpolationAnalyzer.InspectSqlExpression(arg.Expression, state, UnsafeCommandTextInterpolationAnalyzer.OperandPolicy.FlagNonConstant);
        }
    }

    internal static IParameterSymbol? ResolveParameter(ArgumentSyntax argument, int index, IMethodSymbol method)
    {
        if (argument.NameColon is not null)
        {
            var name = argument.NameColon.Name.Identifier.Text;
            return method.Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
        }

        return index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    private static bool IsStringBuilderToString(IMethodSymbol method)
        => string.Equals(method.Name, "ToString", StringComparison.Ordinal)
            && string.Equals(UnsafeCommandTextInterpolationAnalyzer.GetFullTypeName(method.ContainingType), "System.Text.StringBuilder", StringComparison.Ordinal);

    private static void InspectStringBuilderExpression(ExpressionSyntax expression, UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state)
    {
        expression = UnwrapSqlWrappers(expression);
        switch (expression)
        {
            case BaseObjectCreationExpressionSyntax creation
                when creation.ArgumentList is not null
                    && state.Context.SemanticModel.GetSymbolInfo(creation, state.Context.CancellationToken).Symbol is IMethodSymbol ctor:
                InspectStringBuilderArguments(creation.ArgumentList, ctor, state);
                break;
            case InvocationExpressionSyntax invocation:
                InspectStringBuilderInvocation(invocation, state);
                break;
            case IdentifierNameSyntax identifier
                when state.Context.SemanticModel.GetSymbolInfo(identifier, state.Context.CancellationToken).Symbol is ILocalSymbol local:
                InspectStringBuilderLocal(local, identifier, state);
                break;
            case ConditionalExpressionSyntax conditional:
                InspectStringBuilderExpression(conditional.WhenTrue, state);
                InspectStringBuilderExpression(conditional.WhenFalse, state);
                break;
            case SwitchExpressionSyntax switchExpression:
                foreach (var arm in switchExpression.Arms)
                {
                    InspectStringBuilderExpression(arm.Expression, state);
                }

                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.CoalesceExpression):
                InspectStringBuilderExpression(binary.Left, state);
                InspectStringBuilderExpression(binary.Right, state);
                break;
            default:
                UnsafeCommandTextInterpolationAnalyzer.FlagIfUnsafeOperand(expression, state, UnsafeCommandTextInterpolationAnalyzer.OperandPolicy.FlagNonConstant);
                break;
        }
    }

    private static void InspectStringBuilderInvocation(InvocationExpressionSyntax invocation, UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state)
    {
        if (state.Context.SemanticModel.GetSymbolInfo(invocation, state.Context.CancellationToken).Symbol is IMethodSymbol method
            && string.Equals(UnsafeCommandTextInterpolationAnalyzer.GetFullTypeName(method.ContainingType), "System.Text.StringBuilder", StringComparison.Ordinal)
            && StringBuilderMutationMethods.Contains(method.Name))
        {
            InspectStringBuilderArguments(invocation.ArgumentList, method, state);
            if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                InspectStringBuilderExpression(memberAccess.Expression, state);
            }

            return;
        }

        UnsafeCommandTextInterpolationAnalyzer.FlagIfUnsafeOperand(invocation, state, UnsafeCommandTextInterpolationAnalyzer.OperandPolicy.FlagNonConstant);
    }

    private static void InspectStringBuilderLocal(ILocalSymbol local, IdentifierNameSyntax usage, UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state)
    {
        if (!state.TryVisit(local, UnsafeCommandTextInterpolationAnalyzer.OperandPolicy.FlagNonConstant))
        {
            return;
        }

        foreach (var syntaxRef in local.DeclaringSyntaxReferences)
        {
            if (syntaxRef.SyntaxTree == usage.SyntaxTree
                && syntaxRef.GetSyntax(state.Context.CancellationToken) is VariableDeclaratorSyntax { Initializer.Value: { } initializer })
            {
                InspectStringBuilderExpression(initializer, state);
            }
        }

        var scope = UnsafeCommandTextInterpolationAnalyzer.FindEnclosingFunctionBody(usage);
        if (scope is null)
        {
            return;
        }

        InspectStringBuilderBody(scope, local, state);
    }

    private static void InspectStringBuilderBody(SyntaxNode scope, ILocalSymbol local, UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state)
    {
        foreach (var node in scope.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody))
        {
            if (node is AssignmentExpressionSyntax assignment
                && (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression))
                && SymbolEqualityComparer.Default.Equals(
                    state.Context.SemanticModel.GetSymbolInfo(assignment.Left, state.Context.CancellationToken).Symbol,
                    local))
            {
                InspectStringBuilderExpression(assignment.Right, state);
            }
            else if (node is InvocationExpressionSyntax invocation
                && invocation.Expression is MemberAccessExpressionSyntax memberAccess
                && StringBuilderMutationMethods.Contains(memberAccess.Name.Identifier.Text)
                && RootReceiverMatchesLocal(memberAccess.Expression, local, state.Context)
                && state.Context.SemanticModel.GetSymbolInfo(invocation, state.Context.CancellationToken).Symbol is IMethodSymbol method
                && string.Equals(UnsafeCommandTextInterpolationAnalyzer.GetFullTypeName(method.ContainingType), "System.Text.StringBuilder", StringComparison.Ordinal))
            {
                InspectStringBuilderArguments(invocation.ArgumentList, method, state);
            }
        }
    }

    private static bool RootReceiverMatchesLocal(ExpressionSyntax receiver, ILocalSymbol local, SyntaxNodeAnalysisContext context)
    {
        var current = UnwrapSqlWrappers(receiver);
        while (current is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax chained })
        {
            current = UnwrapSqlWrappers(chained.Expression);
        }

        return current is IdentifierNameSyntax identifier
            && SymbolEqualityComparer.Default.Equals(
                context.SemanticModel.GetSymbolInfo(identifier, context.CancellationToken).Symbol,
                local);
    }

    private static void InspectStringBuilderArguments(ArgumentListSyntax argumentList, IMethodSymbol method, UnsafeCommandTextInterpolationAnalyzer.SqlInspectionState state)
    {
        for (var i = 0; i < argumentList.Arguments.Count; i++)
        {
            var arg = argumentList.Arguments[i];
            var parameter = ResolveParameter(arg, i, method);
            if (IsStructuralStringBuilderParameter(parameter))
            {
                continue;
            }

            UnsafeCommandTextInterpolationAnalyzer.InspectSqlExpression(arg.Expression, state, UnsafeCommandTextInterpolationAnalyzer.OperandPolicy.FlagNonConstant);
        }
    }

    private static bool IsStructuralStringBuilderParameter(IParameterSymbol? parameter)
    {
        if (parameter is null)
        {
            return false;
        }

        if (parameter.Ordinal == 0 && IsFormatProviderType(parameter.Type))
        {
            return true;
        }

        return parameter.Type.SpecialType == SpecialType.System_Int32
            && StructuralIntParameterNames.Contains(parameter.Name);
    }

    internal static ExpressionSyntax UnwrapSqlWrappers(ExpressionSyntax expression)
    {
        while (true)
        {
            expression = UnsafeCommandTextInterpolationAnalyzer.UnwrapParentheses(expression);
            if (expression is CastExpressionSyntax cast)
            {
                expression = cast.Expression;
            }
            else if (expression is PostfixUnaryExpressionSyntax postfix
                && postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            {
                expression = postfix.Operand;
            }
            else
            {
                return expression;
            }
        }
    }

    private static UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind ClassifyFormattingInvocation(IMethodSymbol method)
    {
        if (method.ContainingType?.SpecialType == SpecialType.System_String)
        {
            if (string.Equals(method.Name, "Format", StringComparison.Ordinal))
            {
                return UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.Format;
            }

            if (string.Equals(method.Name, "Create", StringComparison.Ordinal))
            {
                if (method.Parameters.Length == 0 || !IsFormatProviderType(method.Parameters[0].Type))
                {
                    return UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.None;
                }

                return IsCharSpanParameter(method)
                    ? UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.FormatWithInitialBuffer
                    : UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.Format;
            }

            return string.Equals(method.Name, "Concat", StringComparison.Ordinal)
                || string.Equals(method.Name, "Join", StringComparison.Ordinal)
                ? UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.Concat
                : UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.None;
        }

        var isFormattableFactory =
            string.Equals(UnsafeCommandTextInterpolationAnalyzer.GetFullTypeName(method.ContainingType), "System.FormattableString", StringComparison.Ordinal)
            && (string.Equals(method.Name, "Invariant", StringComparison.Ordinal)
                || string.Equals(method.Name, "CurrentCulture", StringComparison.Ordinal));
        return isFormattableFactory ? UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.Concat : UnsafeCommandTextInterpolationAnalyzer.FormattingInvocationKind.None;
    }

    private static bool IsCharSpanParameter(IMethodSymbol method)
        => method.Parameters.Length > 1
            && method.Parameters[1].Type is INamedTypeSymbol spanType
            && string.Equals(spanType.Name, "Span", StringComparison.Ordinal)
            && spanType.TypeArguments.Length == 1
            && spanType.TypeArguments[0].SpecialType == SpecialType.System_Char
            && spanType.ContainingNamespace is { } ns
            && string.Equals(ns.ToDisplayString(UnsafeCommandTextInterpolationAnalyzer.FullTypeNameFormat), "System", StringComparison.Ordinal);

    private static bool IsFormatProviderType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (string.Equals(UnsafeCommandTextInterpolationAnalyzer.GetFullTypeName(type), "System.IFormatProvider", StringComparison.Ordinal))
        {
            return true;
        }

        return type.AllInterfaces.Any(
            iface => string.Equals(UnsafeCommandTextInterpolationAnalyzer.GetFullTypeName(iface), "System.IFormatProvider", StringComparison.Ordinal));
    }
}
