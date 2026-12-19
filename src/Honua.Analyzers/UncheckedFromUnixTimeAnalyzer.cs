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

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncheckedFromUnixTimeAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0007";

    private const long MinUnixTimeSeconds = -62_135_596_800L;
    private const long MaxUnixTimeSeconds = 253_402_300_799L;
    private const long MinUnixTimeMilliseconds = -62_135_596_800_000L;
    private const long MaxUnixTimeMilliseconds = 253_402_300_799_999L;

    [Flags]
    private enum BoundFlags
    {
        None = 0,
        Lower = 1,
        Upper = 2,
        Both = Lower | Upper,
    }

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "DateTimeOffset.FromUnixTime* called without range guard or ArgumentOutOfRangeException handler",
        messageFormat: "'{0}' can throw ArgumentOutOfRangeException on out-of-range epoch values. Guard both lower and upper bounds before calling or handle ArgumentOutOfRangeException.",
        category: "Honua.DataIntegrity",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description:
            "System.DateTimeOffset.FromUnixTimeMilliseconds and FromUnixTimeSeconds accept only values " +
            "between DateTimeOffset.MinValue and DateTimeOffset.MaxValue and throw ArgumentOutOfRangeException " +
            "for anything outside that range. Validate both bounds or catch ArgumentOutOfRangeException.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(compilationContext =>
        {
            if (IsExcludedAssembly(compilationContext.Compilation.AssemblyName))
            {
                return;
            }

            compilationContext.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        });
    }

    private static bool IsExcludedAssembly(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return false;
        }

        return assemblyName!.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || assemblyName.IndexOf(".TestKit", StringComparison.OrdinalIgnoreCase) >= 0
            || assemblyName.EndsWith(".TestHost", StringComparison.OrdinalIgnoreCase)
            || assemblyName.EndsWith(".Benchmarks", StringComparison.OrdinalIgnoreCase);
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        if (ReflectionJsonSerializerAnalyzer.IsExcludedFilePath(context.Node.SyntaxTree.FilePath))
        {
            return;
        }

        var invocation = (InvocationExpressionSyntax)context.Node;
        var invokedName = GetInvokedMethodName(invocation);
        if (invokedName is not ("FromUnixTimeMilliseconds" or "FromUnixTimeSeconds"))
        {
            return;
        }

        if (invocation.ArgumentList.Arguments.Count != 1)
        {
            return;
        }

        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method
            || !method.IsStatic
            || !string.Equals(method.ContainingType?.ToDisplayString(), "System.DateTimeOffset", StringComparison.Ordinal))
        {
            return;
        }

        var isMilliseconds = string.Equals(method.Name, "FromUnixTimeMilliseconds", StringComparison.Ordinal);
        var argument = UnwrapParentheses(invocation.ArgumentList.Arguments[0].Expression);
        if (IsGuarded(invocation, argument, isMilliseconds, context))
        {
            return;
        }

        context.ReportDiagnostic(
            Diagnostic.Create(
                Rule,
                invocation.GetLocation(),
                method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
    }

    private static bool IsGuarded(
        InvocationExpressionSyntax invocation,
        ExpressionSyntax argument,
        bool isMilliseconds,
        SyntaxNodeAnalysisContext context)
    {
        if (IsInRangeConstant(argument, isMilliseconds, context))
        {
            return true;
        }

        if (IsNarrowIntegralType(argument, context))
        {
            return true;
        }

        if (IsSafeProducerCall(argument, context))
        {
            return true;
        }

        if (IsProtectedByCatchClause(invocation, context))
        {
            return true;
        }

        var identifierName = ExtractIdentifierName(argument);
        if (identifierName is not null && HasBothBoundsGuard(invocation, identifierName))
        {
            return true;
        }

        return false;
    }

    private static bool IsInRangeConstant(
        ExpressionSyntax argument,
        bool isMilliseconds,
        SyntaxNodeAnalysisContext context)
    {
        var constant = context.SemanticModel.GetConstantValue(argument, context.CancellationToken);
        if (!constant.HasValue || constant.Value is null)
        {
            return false;
        }

        long value;
        try
        {
            value = Convert.ToInt64(constant.Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }

        return isMilliseconds
            ? value >= MinUnixTimeMilliseconds && value <= MaxUnixTimeMilliseconds
            : value >= MinUnixTimeSeconds && value <= MaxUnixTimeSeconds;
    }

    private static bool IsNarrowIntegralType(ExpressionSyntax argument, SyntaxNodeAnalysisContext context)
    {
        var typeInfo = context.SemanticModel.GetTypeInfo(argument, context.CancellationToken);
        return typeInfo.Type?.SpecialType is SpecialType.System_SByte
            or SpecialType.System_Byte
            or SpecialType.System_Int16
            or SpecialType.System_UInt16
            or SpecialType.System_Int32
            or SpecialType.System_UInt32;
    }

    private static bool IsSafeProducerCall(ExpressionSyntax argument, SyntaxNodeAnalysisContext context)
    {
        if (argument is not InvocationExpressionSyntax call)
        {
            return false;
        }

        if (context.SemanticModel.GetSymbolInfo(call, context.CancellationToken).Symbol is not IMethodSymbol method)
        {
            return false;
        }

        var containingType = method.ContainingType?.ToDisplayString();
        if (string.Equals(containingType, "System.DateTimeOffset", StringComparison.Ordinal)
            && method.Name is "ToUnixTimeSeconds" or "ToUnixTimeMilliseconds")
        {
            return true;
        }

        return string.Equals(containingType, "System.Math", StringComparison.Ordinal)
            && string.Equals(method.Name, "Clamp", StringComparison.Ordinal);
    }

    private static bool IsProtectedByCatchClause(SyntaxNode node, SyntaxNodeAnalysisContext context)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is LambdaExpressionSyntax or LocalFunctionStatementSyntax or MethodDeclarationSyntax)
            {
                return false;
            }

            if (current is TryStatementSyntax tryStatement
                && tryStatement.Block.Span.Contains(node.Span)
                && tryStatement.Catches.Any(clause => CatchCoversArgumentOutOfRange(clause, context)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CatchCoversArgumentOutOfRange(CatchClauseSyntax clause, SyntaxNodeAnalysisContext context)
    {
        if (clause.Declaration is null)
        {
            return true;
        }

        var caughtType = ResolveTypeSymbol(clause.Declaration.Type, context);
        if (!IsCoveringExceptionType(caughtType))
        {
            return false;
        }

        if (clause.Filter is null)
        {
            return true;
        }

        return FilterCoversArgumentOutOfRange(clause.Filter.FilterExpression, context);
    }

    private static ITypeSymbol? ResolveTypeSymbol(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
        => context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol as ITypeSymbol
            ?? context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;

    private static bool IsCoveringExceptionType(ITypeSymbol? type)
        => type?.ToDisplayString() is "System.ArgumentOutOfRangeException"
            or "System.ArgumentException"
            or "System.SystemException"
            or "System.Exception";

    private static bool FilterCoversArgumentOutOfRange(ExpressionSyntax filter, SyntaxNodeAnalysisContext context)
    {
        var unwrapped = UnwrapParentheses(filter);
        switch (unwrapped)
        {
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression):
                return FilterCoversArgumentOutOfRange(binary.Left, context)
                    || FilterCoversArgumentOutOfRange(binary.Right, context);

            case IsPatternExpressionSyntax isPattern:
                return PatternCoversArgumentOutOfRange(isPattern.Pattern, context);

            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.IsExpression):
                return IsCoveringExceptionType(ResolveTypeSymbol(binary.Right, context));

            default:
                return false;
        }
    }

    private static bool PatternCoversArgumentOutOfRange(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        switch (pattern)
        {
            case ParenthesizedPatternSyntax paren:
                return PatternCoversArgumentOutOfRange(paren.Pattern, context);

            case BinaryPatternSyntax binary when binary.IsKind(SyntaxKind.OrPattern):
                return PatternCoversArgumentOutOfRange(binary.Left, context)
                    || PatternCoversArgumentOutOfRange(binary.Right, context);

            case TypePatternSyntax typePattern:
                return IsCoveringExceptionType(ResolveTypeSymbol(typePattern.Type, context));

            case DeclarationPatternSyntax declPattern:
                return IsCoveringExceptionType(ResolveTypeSymbol(declPattern.Type, context));

            case ConstantPatternSyntax constantPattern:
                return IsCoveringExceptionType(ResolveTypeSymbol(constantPattern.Expression, context));

            default:
                return false;
        }
    }

    private static bool HasBothBoundsGuard(SyntaxNode invocation, string variableName)
    {
        var bounds = BoundFlags.None;

        for (SyntaxNode? child = invocation, parent = invocation.Parent;
            parent is not null;
            child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case IfStatementSyntax ifStatement:
                    if (child == ifStatement.Statement)
                    {
                        bounds |= ExtractBounds(ifStatement.Condition, variableName, expectTrue: true);
                    }
                    else if (child == ifStatement.Else)
                    {
                        bounds |= ExtractBounds(ifStatement.Condition, variableName, expectTrue: false);
                    }

                    break;

                case ConditionalExpressionSyntax conditional:
                    if (child == conditional.WhenTrue)
                    {
                        bounds |= ExtractBounds(conditional.Condition, variableName, expectTrue: true);
                    }
                    else if (child == conditional.WhenFalse)
                    {
                        bounds |= ExtractBounds(conditional.Condition, variableName, expectTrue: false);
                    }

                    break;

                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression) && child == binary.Right:
                    bounds |= ExtractBounds(binary.Left, variableName, expectTrue: true);
                    break;

                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression) && child == binary.Right:
                    bounds |= ExtractBounds(binary.Left, variableName, expectTrue: false);
                    break;

                case SwitchExpressionArmSyntax arm when child == arm.Expression:
                    if (PatternBindsIdentifier(arm.Pattern, variableName))
                    {
                        bounds |= ExtractPatternBounds(arm.Pattern, expectTrue: true);
                    }

                    if (arm.WhenClause is not null)
                    {
                        bounds |= ExtractBounds(arm.WhenClause.Condition, variableName, expectTrue: true);
                    }

                    break;

                case BlockSyntax block when child is StatementSyntax statement:
                    bounds |= ExtractPrecedingGuardBounds(block, statement, variableName);
                    break;

                case LambdaExpressionSyntax or LocalFunctionStatementSyntax or MethodDeclarationSyntax:
                    return bounds == BoundFlags.Both;
            }

            if (bounds == BoundFlags.Both)
            {
                return true;
            }
        }

        return bounds == BoundFlags.Both;
    }

    private static BoundFlags ExtractPrecedingGuardBounds(
        BlockSyntax block,
        StatementSyntax currentStatement,
        string variableName)
    {
        var bounds = BoundFlags.None;
        foreach (var statement in block.Statements)
        {
            if (statement == currentStatement)
            {
                break;
            }

            if (statement is not IfStatementSyntax ifStatement)
            {
                continue;
            }

            if (AlwaysExits(ifStatement.Statement))
            {
                bounds |= ExtractBounds(ifStatement.Condition, variableName, expectTrue: false);
            }
            else if (ifStatement.Else is not null && AlwaysExits(ifStatement.Else.Statement))
            {
                bounds |= ExtractBounds(ifStatement.Condition, variableName, expectTrue: true);
            }

            if (bounds == BoundFlags.Both)
            {
                return bounds;
            }
        }

        return bounds;
    }

    private static bool AlwaysExits(StatementSyntax statement)
    {
        switch (statement)
        {
            case ReturnStatementSyntax or ThrowStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax or GotoStatementSyntax:
                return true;

            case BlockSyntax block:
                return block.Statements.Count > 0 && AlwaysExits(block.Statements[block.Statements.Count - 1]);

            default:
                return false;
        }
    }

    private static BoundFlags ExtractBounds(ExpressionSyntax expression, string variableName, bool expectTrue)
    {
        var unwrapped = UnwrapParentheses(expression);
        switch (unwrapped)
        {
            case PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.LogicalNotExpression):
                return ExtractBounds(unary.Operand, variableName, !expectTrue);

            case BinaryExpressionSyntax binary when expectTrue && binary.IsKind(SyntaxKind.LogicalAndExpression):
                return ExtractBounds(binary.Left, variableName, true)
                    | ExtractBounds(binary.Right, variableName, true);

            case BinaryExpressionSyntax binary when !expectTrue && binary.IsKind(SyntaxKind.LogicalOrExpression):
                return ExtractBounds(binary.Left, variableName, false)
                    | ExtractBounds(binary.Right, variableName, false);

            case IsPatternExpressionSyntax isPattern
                when string.Equals(ExtractIdentifierName(isPattern.Expression), variableName, StringComparison.Ordinal):
                return ExtractPatternBounds(isPattern.Pattern, expectTrue);

            case BinaryExpressionSyntax comparison when IsRelationalOperator(comparison.Kind()):
                return ExtractComparisonBounds(comparison, variableName, expectTrue);

            default:
                return BoundFlags.None;
        }
    }

    private static BoundFlags ExtractComparisonBounds(
        BinaryExpressionSyntax comparison,
        string variableName,
        bool expectTrue)
    {
        var kind = comparison.Kind();
        if (string.Equals(ExtractIdentifierName(comparison.Left), variableName, StringComparison.Ordinal))
        {
            return MapRelationalKind(kind, expectTrue);
        }

        if (string.Equals(ExtractIdentifierName(comparison.Right), variableName, StringComparison.Ordinal))
        {
            return MapRelationalKind(FlipRelationalKind(kind), expectTrue);
        }

        return BoundFlags.None;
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

    private static BoundFlags ExtractPatternBounds(PatternSyntax pattern, bool expectTrue)
    {
        switch (pattern)
        {
            case ParenthesizedPatternSyntax paren:
                return ExtractPatternBounds(paren.Pattern, expectTrue);

            case UnaryPatternSyntax notPattern when notPattern.IsKind(SyntaxKind.NotPattern):
                return ExtractPatternBounds(notPattern.Pattern, !expectTrue);

            case BinaryPatternSyntax andPattern when expectTrue && andPattern.IsKind(SyntaxKind.AndPattern):
                return ExtractPatternBounds(andPattern.Left, true)
                    | ExtractPatternBounds(andPattern.Right, true);

            case BinaryPatternSyntax orPattern when !expectTrue && orPattern.IsKind(SyntaxKind.OrPattern):
                return ExtractPatternBounds(orPattern.Left, false)
                    | ExtractPatternBounds(orPattern.Right, false);

            case RelationalPatternSyntax relational:
                return MapOperatorToken(relational.OperatorToken.Kind(), expectTrue);

            default:
                return BoundFlags.None;
        }
    }

    private static bool IsRelationalOperator(SyntaxKind kind)
        => kind is SyntaxKind.GreaterThanExpression
            or SyntaxKind.GreaterThanOrEqualExpression
            or SyntaxKind.LessThanExpression
            or SyntaxKind.LessThanOrEqualExpression;

    private static SyntaxKind FlipRelationalKind(SyntaxKind kind)
        => kind switch
        {
            SyntaxKind.GreaterThanExpression => SyntaxKind.LessThanExpression,
            SyntaxKind.GreaterThanOrEqualExpression => SyntaxKind.LessThanOrEqualExpression,
            SyntaxKind.LessThanExpression => SyntaxKind.GreaterThanExpression,
            SyntaxKind.LessThanOrEqualExpression => SyntaxKind.GreaterThanOrEqualExpression,
            _ => kind,
        };

    private static BoundFlags MapRelationalKind(SyntaxKind kind, bool expectTrue)
        => kind switch
        {
            SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
                => expectTrue ? BoundFlags.Lower : BoundFlags.Upper,
            SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                => expectTrue ? BoundFlags.Upper : BoundFlags.Lower,
            _ => BoundFlags.None,
        };

    private static BoundFlags MapOperatorToken(SyntaxKind tokenKind, bool expectTrue)
        => tokenKind switch
        {
            SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken
                => expectTrue ? BoundFlags.Lower : BoundFlags.Upper,
            SyntaxKind.LessThanToken or SyntaxKind.LessThanEqualsToken
                => expectTrue ? BoundFlags.Upper : BoundFlags.Lower,
            _ => BoundFlags.None,
        };

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
            SimpleNameSyntax simpleName => simpleName.Identifier.Text,
            _ => null,
        };

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax paren)
        {
            expression = paren.Expression;
        }

        return expression;
    }

    private static string? ExtractIdentifierName(ExpressionSyntax expression)
    {
        var current = UnwrapParentheses(expression);
        while (current is CastExpressionSyntax cast)
        {
            current = UnwrapParentheses(cast.Expression);
        }

        return current is IdentifierNameSyntax id ? id.Identifier.ValueText : null;
    }
}
