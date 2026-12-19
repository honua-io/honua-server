// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal enum EpochUnit
{
    Seconds,
    Milliseconds,
}

internal enum ConditionPolarity
{
    ExpectTrue,
    ExpectFalse,
}

internal sealed class EpochTarget
{
    public EpochTarget(InvocationExpressionSyntax invocation, ExpressionSyntax argument)
    {
        Invocation = invocation;
        Argument = argument;
    }

    public InvocationExpressionSyntax Invocation { get; }
    public ExpressionSyntax Argument { get; }
}

internal sealed class EpochCallContext
{
    public EpochCallContext(
        EpochTarget target,
        EpochUnit unit,
        SyntaxNodeAnalysisContext analysisContext)
    {
        Target = target;
        Unit = unit;
        AnalysisContext = analysisContext;
    }

    public EpochTarget Target { get; }
    public InvocationExpressionSyntax Invocation => Target.Invocation;
    public ExpressionSyntax Argument => Target.Argument;
    public EpochUnit Unit { get; }
    public SyntaxNodeAnalysisContext AnalysisContext { get; }
}

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncheckedFromUnixTimeAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0007";

    internal const long MinUnixTimeSeconds = -62_135_596_800L;
    internal const long MaxUnixTimeSeconds = 253_402_300_799L;
    internal const long MinUnixTimeMilliseconds = -62_135_596_800_000L;
    internal const long MaxUnixTimeMilliseconds = 253_402_300_799_999L;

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

    internal static (long Min, long Max) GetRange(EpochUnit unit)
        => unit == EpochUnit.Milliseconds
            ? (MinUnixTimeMilliseconds, MaxUnixTimeMilliseconds)
            : (MinUnixTimeSeconds, MaxUnixTimeSeconds);

    internal static bool IsValueInRange(long value, EpochUnit unit)
    {
        var (min, max) = GetRange(unit);
        return value >= min && value <= max;
    }

    internal static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax paren)
        {
            expression = paren.Expression;
        }

        return expression;
    }

    internal static string? ExtractIdentifierName(ExpressionSyntax expression)
    {
        var current = UnwrapParentheses(expression);
        while (current is CastExpressionSyntax cast)
        {
            current = UnwrapParentheses(cast.Expression);
        }

        return current is IdentifierNameSyntax id ? id.Identifier.ValueText : null;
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
        if (invokedName is not ("FromUnixTimeMilliseconds" or "FromUnixTimeSeconds")
            || invocation.ArgumentList.Arguments.Count != 1)
        {
            return;
        }

        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method
            || !method.IsStatic
            || !string.Equals(method.ContainingType?.ToDisplayString(), "System.DateTimeOffset", StringComparison.Ordinal))
        {
            return;
        }

        var unit = string.Equals(method.Name, "FromUnixTimeMilliseconds", StringComparison.Ordinal)
            ? EpochUnit.Milliseconds
            : EpochUnit.Seconds;
        var argument = UnwrapParentheses(invocation.ArgumentList.Arguments[0].Expression);
        var request = new EpochCallContext(new EpochTarget(invocation, argument), unit, context);
        if (IsGuarded(request))
        {
            return;
        }

        context.ReportDiagnostic(
            Diagnostic.Create(
                Rule,
                invocation.GetLocation(),
                method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
    }

    private static bool IsGuarded(EpochCallContext request)
    {
        if (FromUnixTimeThresholdResolver.TryResolveConstant(request.Argument, request.AnalysisContext) is { } constantValue
            && IsValueInRange(constantValue, request.Unit))
        {
            return true;
        }

        if (IsNarrowIntegralType(request.Argument, request.AnalysisContext))
        {
            return true;
        }

        if (IsSafeProducerCall(request))
        {
            return true;
        }

        if (FromUnixTimeExceptionGuard.IsProtectedByCatchClause(request.Invocation, request.AnalysisContext))
        {
            return true;
        }

        var identifierName = ExtractIdentifierName(request.Argument);
        return identifierName is not null && FromUnixTimeBoundsGuard.HasBothBoundsGuard(request, identifierName);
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

    private static bool IsSafeProducerCall(EpochCallContext request)
    {
        if (request.Argument is not InvocationExpressionSyntax call)
        {
            return false;
        }

        if (request.AnalysisContext.SemanticModel.GetSymbolInfo(call, request.AnalysisContext.CancellationToken).Symbol is not IMethodSymbol method)
        {
            return false;
        }

        var containingType = method.ContainingType?.ToDisplayString();
        if (string.Equals(containingType, "System.DateTimeOffset", StringComparison.Ordinal))
        {
            return IsMatchingUnixTimeProducer(method.Name, request.Unit);
        }

        return string.Equals(containingType, "System.Math", StringComparison.Ordinal)
            && string.Equals(method.Name, "Clamp", StringComparison.Ordinal)
            && AreClampBoundsInRange(call, request);
    }

    private static bool IsMatchingUnixTimeProducer(string methodName, EpochUnit targetUnit)
        => targetUnit == EpochUnit.Milliseconds
            ? string.Equals(methodName, "ToUnixTimeMilliseconds", StringComparison.Ordinal)
            : string.Equals(methodName, "ToUnixTimeSeconds", StringComparison.Ordinal);

    private static bool AreClampBoundsInRange(InvocationExpressionSyntax clampCall, EpochCallContext request)
    {
        if (clampCall.ArgumentList.Arguments.Count != 3)
        {
            return false;
        }

        var minValue = FromUnixTimeThresholdResolver.TryResolve(
            clampCall.ArgumentList.Arguments[1].Expression, request.Unit, request.AnalysisContext);
        var maxValue = FromUnixTimeThresholdResolver.TryResolve(
            clampCall.ArgumentList.Arguments[2].Expression, request.Unit, request.AnalysisContext);

        return minValue is { } min
            && maxValue is { } max
            && IsValueInRange(min, request.Unit)
            && IsValueInRange(max, request.Unit);
    }

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
            SimpleNameSyntax simpleName => simpleName.Identifier.Text,
            _ => null,
        };
}
