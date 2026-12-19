// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RefusedLayerInvariantAnalyzer : DiagnosticAnalyzer
{
    public const string BroadCatchDiagnosticId = "HN0006a";
    public const string MissingFieldMaskDiagnosticId = "HN0006b";

    private const string ResourceAccessDeniedName = "ResourceAccessDeniedException";
    private const string MapsAttributeName = "MapsResourceAccessDenied";
    private const string ChecksFieldMaskAttributeName = "ChecksFieldMaskAtCaller";

    private static readonly ImmutableHashSet<string> BroadCatchAssemblies =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "Honua.Server",
            "Honua.Ai",
            "Honua.Io",
            "Honua.Protocols");

    private static readonly ImmutableHashSet<string> FieldMaskAssemblies =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "Honua.Server",
            "Honua.Ai",
            "Honua.Io",
            "Honua.Protocols",
            "Honua.Hosting");

    private static readonly ImmutableHashSet<string> RefusalBoundaryTypes =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "IFeatureReader",
            "ISpatialAnalyticsReader",
            "ProtocolEditGate",
            "OgcFeatureEditGate",
            "PrintingToolsRequestHandlers");

    private static readonly ImmutableHashSet<string> CanonicalMapperUnqualifiedNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "CreateReaderFailureResult",
            "MapEnrichmentExecutionFailure");

    private static readonly ImmutableHashSet<string> RasterOnlyTypeAllowlist =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "Wcs20Handler");

    private static readonly DiagnosticDescriptor BroadCatchRule = new(
        id: BroadCatchDiagnosticId,
        title: "Broad catch swallows ResourceAccessDeniedException at request boundary",
        messageFormat: "Broad catch in '{0}' may convert ResourceAccessDeniedException into a generic failure. Add a sibling catch (ResourceAccessDeniedException), narrow the when filter, delegate to a canonical mapper, or add '// honua-allow: HN0006a <reason>'.",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description:
            "Request-boundary catch clauses that catch System.Exception and return an error response " +
            "without preserving ResourceAccessDeniedException turn refused-layer 403 decisions into 500 " +
            "or generic failures.");

    private static readonly DiagnosticDescriptor MissingFieldMaskRule = new(
        id: MissingFieldMaskDiagnosticId,
        title: "Resource access check missing field-mask refusal check",
        messageFormat: "'{0}' calls '{1}' without checking caller-visible field masks in the same method. Call CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync or mark an internal helper with [ChecksFieldMaskAtCaller].",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description:
            "Checking AccessPolicyHelpers resource access without also checking caller-visible field masks " +
            "can advertise or render layers that are fully refused for the caller by field-mask policy.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(BroadCatchRule, MissingFieldMaskRule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(RegisterCompilationActions);
    }

    private static void RegisterCompilationActions(CompilationStartAnalysisContext context)
    {
        var assemblyName = context.Compilation.AssemblyName;
        if (IsExcludedAssembly(assemblyName))
        {
            return;
        }

        if (IsTargetAssembly(assemblyName, BroadCatchAssemblies))
        {
            context.RegisterSyntaxNodeAction(AnalyzeCatchClause, SyntaxKind.CatchClause);
        }

        if (IsTargetAssembly(assemblyName, FieldMaskAssemblies))
        {
            context.RegisterSyntaxNodeAction(AnalyzeAccessInvocation, SyntaxKind.InvocationExpression);
        }
    }

    private static bool IsExcludedAssembly(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return true;
        }

        return assemblyName!.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || assemblyName.IndexOf(".TestKit", StringComparison.OrdinalIgnoreCase) >= 0
            || assemblyName.EndsWith(".TestHost", StringComparison.OrdinalIgnoreCase)
            || assemblyName.EndsWith(".Benchmarks", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTargetAssembly(string? assemblyName, ImmutableHashSet<string> exactNames)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return false;
        }

        return exactNames.Contains(assemblyName!)
            || assemblyName!.StartsWith("Honua.Protocols.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath!.Replace('\\', '/');
        return normalized.IndexOf("/tests/", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf("/scripts/", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void AnalyzeCatchClause(SyntaxNodeAnalysisContext context)
    {
        if (IsExcludedFilePath(context.Node.SyntaxTree.FilePath))
        {
            return;
        }

        var catchClause = (CatchClauseSyntax)context.Node;
        if (catchClause.Parent is not TryStatementSyntax tryStatement)
        {
            return;
        }

        var scope = new CatchAnalysisScope(catchClause, tryStatement, context);
        if (!ShouldReportBroadCatch(in scope))
        {
            return;
        }

        var memberName = context.ContainingSymbol?.Name ?? "(unknown)";
        context.ReportDiagnostic(
            Diagnostic.Create(BroadCatchRule, catchClause.CatchKeyword.GetLocation(), memberName));
    }

    private static bool ShouldReportBroadCatch(in CatchAnalysisScope scope)
    {
        if (!IsBroadExceptionCatch(scope.CatchClause, scope.Context))
        {
            return false;
        }

        if (HasAllowComment(scope.CatchClause, BroadCatchDiagnosticId)
            || HasAllowComment(scope.TryStatement, BroadCatchDiagnosticId))
        {
            return false;
        }

        if (HasPrecedingRefusalCatch(scope.TryStatement, scope.CatchClause, scope.Context)
            || FilterExcludesRefusal(scope.CatchClause.Filter, scope.Context))
        {
            return false;
        }

        if (!ReturnsErrorResponse(scope.CatchClause, scope.Context)
            || DelegatesToCanonicalMapper(scope.CatchClause, scope.Context))
        {
            return false;
        }

        return TryCallsRefusalBoundary(scope.TryStatement.Block, scope.Context);
    }

    private static bool IsBroadExceptionCatch(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        if (catchClause.Declaration is null)
        {
            return true;
        }

        var caughtType = ResolveTypeSyntax(catchClause.Declaration.Type, context);
        return string.Equals(caughtType?.ToDisplayString(), "System.Exception", StringComparison.Ordinal);
    }

    private static bool HasPrecedingRefusalCatch(
        TryStatementSyntax tryStatement,
        CatchClauseSyntax currentCatch,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var sibling in tryStatement.Catches)
        {
            if (sibling == currentCatch)
            {
                return false;
            }

            if (sibling.Filter is not null || sibling.Declaration is null)
            {
                continue;
            }

            var caughtType = ResolveTypeSyntax(sibling.Declaration.Type, context);
            if (IsResourceAccessDeniedType(caughtType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FilterExcludesRefusal(CatchFilterClauseSyntax? filter, SyntaxNodeAnalysisContext context)
        => filter is not null && ExpressionExcludesRefusal(filter.FilterExpression, context);

    private static bool ExpressionExcludesRefusal(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        expression = UnwrapParentheses(expression);
        if (expression is BinaryExpressionSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.LogicalAndExpression =>
                    ExpressionExcludesRefusal(binary.Left, context) || ExpressionExcludesRefusal(binary.Right, context),
                SyntaxKind.LogicalOrExpression =>
                    ExpressionExcludesRefusal(binary.Left, context) && ExpressionExcludesRefusal(binary.Right, context),
                SyntaxKind.IsExpression => IsSafePositiveAllowlistType(ResolveTypeSyntax(binary.Right, context)),
                _ => false,
            };
        }

        if (expression is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.LogicalNotExpression))
        {
            return NegatedExpressionMatchesRefusal(unary.Operand, context);
        }

        return expression is IsPatternExpressionSyntax isPattern
            && PatternExcludesRefusal(isPattern.Pattern, context);
    }

    private static bool NegatedExpressionMatchesRefusal(ExpressionSyntax operand, SyntaxNodeAnalysisContext context)
    {
        operand = UnwrapParentheses(operand);
        if (operand is IsPatternExpressionSyntax isPattern)
        {
            return PatternMatchesRefusal(isPattern.Pattern, context);
        }

        if (operand is BinaryExpressionSyntax isExpr && isExpr.IsKind(SyntaxKind.IsExpression))
        {
            var type = ResolveTypeSyntax(isExpr.Right, context);
            return IsResourceAccessDeniedType(type) || IsBaseOfRefusal(type);
        }

        return false;
    }

    private static bool PatternExcludesRefusal(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        if (pattern is ParenthesizedPatternSyntax parenthesized)
        {
            return PatternExcludesRefusal(parenthesized.Pattern, context);
        }

        if (pattern is UnaryPatternSyntax unary && unary.IsKind(SyntaxKind.NotPattern))
        {
            return PatternMatchesRefusal(unary.Pattern, context);
        }

        if (pattern is BinaryPatternSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.AndPattern =>
                    PatternExcludesRefusal(binary.Left, context) || PatternExcludesRefusal(binary.Right, context),
                SyntaxKind.OrPattern =>
                    PatternExcludesRefusal(binary.Left, context) && PatternExcludesRefusal(binary.Right, context),
                _ => false,
            };
        }

        return PatternIsSafeAllowlist(pattern, context);
    }

    private static bool PatternIsSafeAllowlist(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
        => IsSafePositiveAllowlistType(TryResolvePatternType(pattern, context));

    private static bool PatternMatchesRefusal(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        if (pattern is ParenthesizedPatternSyntax parenthesized)
        {
            return PatternMatchesRefusal(parenthesized.Pattern, context);
        }

        if (pattern is BinaryPatternSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.OrPattern =>
                    PatternMatchesRefusal(binary.Left, context) || PatternMatchesRefusal(binary.Right, context),
                SyntaxKind.AndPattern =>
                    PatternMatchesRefusal(binary.Left, context) && PatternMatchesRefusal(binary.Right, context),
                _ => false,
            };
        }

        var type = TryResolvePatternType(pattern, context);
        return IsResourceAccessDeniedType(type) || IsBaseOfRefusal(type);
    }

    private static ITypeSymbol? TryResolvePatternType(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        var syntax = pattern switch
        {
            TypePatternSyntax typePattern => typePattern.Type,
            DeclarationPatternSyntax declPattern => declPattern.Type,
            ConstantPatternSyntax constPattern => constPattern.Expression,
            _ => null,
        };

        return syntax is null
            ? null
            : context.SemanticModel.GetSymbolInfo(syntax, context.CancellationToken).Symbol as ITypeSymbol;
    }

    private static ITypeSymbol? ResolveTypeSyntax(ExpressionSyntax syntax, SyntaxNodeAnalysisContext context)
        => context.SemanticModel.GetSymbolInfo(syntax, context.CancellationToken).Symbol as ITypeSymbol
            ?? context.SemanticModel.GetTypeInfo(syntax, context.CancellationToken).Type;

    private static bool IsSafePositiveAllowlistType(ITypeSymbol? type)
        => type is not null
            && type.TypeKind != TypeKind.Error
            && !IsResourceAccessDeniedType(type)
            && !IsBaseOfRefusal(type);

    private static bool IsBaseOfRefusal(ITypeSymbol? type)
    {
        var name = type?.ToDisplayString();
        return string.Equals(name, "System.Exception", StringComparison.Ordinal)
            || string.Equals(name, "object", StringComparison.Ordinal)
            || string.Equals(name, "System.Object", StringComparison.Ordinal);
    }

    private static bool IsResourceAccessDeniedType(ITypeSymbol? type)
        => type is not null
            && (string.Equals(type.Name, ResourceAccessDeniedName, StringComparison.Ordinal)
                || string.Equals(type.ToDisplayString(), "Honua.Core.Exceptions.ResourceAccessDeniedException", StringComparison.Ordinal));

    private static bool ReturnsErrorResponse(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        foreach (var node in catchClause.Block.DescendantNodes(IsSameFunctionBody))
        {
            if (node is ReturnStatementSyntax { Expression: { } expr } && IsErrorReturnExpression(expr, context))
            {
                return true;
            }

            if (node is ThrowStatementSyntax { Expression: { } thrown } && IsRpcExceptionExpression(thrown, context))
            {
                return true;
            }

            if (node is AssignmentExpressionSyntax assignment && IsStatusCodeWrite(assignment, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsErrorReturnExpression(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        var type = context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;
        if (IsErrorResponseType(type))
        {
            return true;
        }

        if (expression is InvocationExpressionSyntax invocation)
        {
            var receiverName = GetReceiverTypeOrIdentifierName(invocation);
            var methodName = GetInvokedMethodName(invocation);
            if (string.Equals(receiverName, "Results", StringComparison.Ordinal)
                || string.Equals(receiverName, "TypedResults", StringComparison.Ordinal)
                || string.Equals(methodName, "CreateErrorResponse", StringComparison.Ordinal)
                || string.Equals(methodName, "CreateInternalServerError", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsErrorResponseType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (IsNamedErrorResponseType(type))
        {
            return true;
        }

        return type.AllInterfaces.Any(IsNamedErrorResponseType)
            || (type.BaseType is not null && IsErrorResponseType(type.BaseType));
    }

    private static bool IsNamedErrorResponseType(ITypeSymbol type)
        => string.Equals(type.ToDisplayString(), "Microsoft.AspNetCore.Http.IResult", StringComparison.Ordinal)
            || string.Equals(type.Name, "IResult", StringComparison.Ordinal)
            || string.Equals(type.Name, "ODataBatchResponseItem", StringComparison.Ordinal);

    private static bool IsRpcExceptionExpression(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        var type = context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;
        while (type is not null)
        {
            if (string.Equals(type.Name, "RpcException", StringComparison.Ordinal))
            {
                return true;
            }

            type = type.BaseType;
        }

        return false;
    }

    private static bool IsStatusCodeWrite(AssignmentExpressionSyntax assignment, SyntaxNodeAnalysisContext context)
    {
        if (assignment.Left is not MemberAccessExpressionSyntax memberAccess
            || !string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal))
        {
            return false;
        }

        var receiverType = context.SemanticModel.GetTypeInfo(memberAccess.Expression, context.CancellationToken).Type;
        if (string.Equals(receiverType?.ToDisplayString(), "Microsoft.AspNetCore.Http.HttpResponse", StringComparison.Ordinal)
            || string.Equals(receiverType?.Name, "HttpResponse", StringComparison.Ordinal))
        {
            return true;
        }

        return memberAccess.Expression is MemberAccessExpressionSyntax inner
            && string.Equals(inner.Name.Identifier.Text, "Response", StringComparison.Ordinal);
    }

    private static bool DelegatesToCanonicalMapper(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        var exceptionSymbol = catchClause.Declaration is null
            ? null
            : context.SemanticModel.GetDeclaredSymbol(catchClause.Declaration, context.CancellationToken);

        foreach (var node in catchClause.Block.DescendantNodes(IsUnconditionalCatchNode))
        {
            if (node is not InvocationExpressionSyntax invocation)
            {
                continue;
            }

            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (!IsCanonicalMapperCall(invocation, method))
            {
                continue;
            }

            if (exceptionSymbol is null || InvocationPassesSymbol(invocation, exceptionSymbol, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCanonicalMapperCall(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        if (method is not null && HasAttributeNamed(method, MapsAttributeName))
        {
            return true;
        }

        var methodName = method?.Name ?? GetInvokedMethodName(invocation);
        var typeName = method?.ContainingType?.Name ?? GetReceiverTypeOrIdentifierName(invocation);

        if (methodName is null)
        {
            return false;
        }

        if (CanonicalMapperUnqualifiedNames.Contains(methodName))
        {
            return true;
        }

        return IsCanonicalTypeAndMethod(typeName, methodName);
    }

    private static bool IsCanonicalTypeAndMethod(string? typeName, string methodName)
        => (string.Equals(typeName, "StandardErrorHelpers", StringComparison.Ordinal)
                && (string.Equals(methodName, "CreateFromException", StringComparison.Ordinal)
                    || string.Equals(methodName, "CreateQueryFailure", StringComparison.Ordinal)
                    || string.Equals(methodName, "CreateReadFailure", StringComparison.Ordinal)))
            || (string.Equals(typeName, "ODataUtilityService", StringComparison.Ordinal)
                && string.Equals(methodName, "CreateODataFailure", StringComparison.Ordinal))
            || (string.Equals(typeName, "ExceptionMapper", StringComparison.Ordinal)
                && string.Equals(methodName, "Map", StringComparison.Ordinal));

    private static bool InvocationPassesSymbol(
        InvocationExpressionSyntax invocation,
        ISymbol targetSymbol,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var argSymbol = context.SemanticModel.GetSymbolInfo(argument.Expression, context.CancellationToken).Symbol;
            if (SymbolEqualityComparer.Default.Equals(argSymbol, targetSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryCallsRefusalBoundary(BlockSyntax tryBlock, SyntaxNodeAnalysisContext context)
    {
        foreach (var invocation in tryBlock.DescendantNodes(IsSameFunctionBody).OfType<InvocationExpressionSyntax>())
        {
            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (IsRefusalBoundaryCall(invocation, method))
            {
                return true;
            }

            if (method is not null && LocalHelperCallsRefusalBoundary(method, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LocalHelperCallsRefusalBoundary(IMethodSymbol method, SyntaxNodeAnalysisContext context)
    {
        var containingType = context.ContainingSymbol?.ContainingType;
        if (containingType is null || !SymbolEqualityComparer.Default.Equals(method.ContainingType, containingType))
        {
            return false;
        }

        var tree = context.Node.SyntaxTree;
        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
        {
            if (syntaxRef.SyntaxTree != tree)
            {
                continue;
            }

            var decl = syntaxRef.GetSyntax(context.CancellationToken);
            if (decl is not MethodDeclarationSyntax methodDecl || methodDecl.Body is null && methodDecl.ExpressionBody is null)
            {
                continue;
            }

            var body = (SyntaxNode?)methodDecl.Body ?? methodDecl.ExpressionBody!.Expression;
            if (BodyDirectlyCallsRefusalBoundary(body, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool BodyDirectlyCallsRefusalBoundary(SyntaxNode body, SyntaxNodeAnalysisContext context)
    {
        foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (IsRefusalBoundaryCall(invocation, method))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRefusalBoundaryCall(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        var methodName = method?.Name ?? GetInvokedMethodName(invocation);
        var typeName = method?.ContainingType?.Name ?? GetReceiverTypeOrIdentifierName(invocation);
        var receiverType = method?.ReceiverType?.Name;

        if (string.Equals(typeName, "IFieldMaskSource", StringComparison.Ordinal)
            && string.Equals(methodName, "ResolveAsync", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(typeName, "CallerVisibleSchema", StringComparison.Ordinal)
            && (string.Equals(methodName, "HideMaskedFieldsAsync", StringComparison.Ordinal)
                || string.Equals(methodName, "HideMaskedFieldsUnlessRefusedAsync", StringComparison.Ordinal)))
        {
            return true;
        }

        return (typeName is not null && RefusalBoundaryTypes.Contains(typeName))
            || (receiverType is not null && RefusalBoundaryTypes.Contains(receiverType))
            || (method?.ContainingType is { } ct && ImplementsRefusalBoundaryInterface(ct));
    }

    private static bool ImplementsRefusalBoundaryInterface(INamedTypeSymbol type)
        => type.AllInterfaces.Any(iface => RefusalBoundaryTypes.Contains(iface.Name));

    private static void AnalyzeAccessInvocation(SyntaxNodeAnalysisContext context)
    {
        var filePath = context.Node.SyntaxTree.FilePath;
        if (IsExcludedFilePath(filePath) || IsExcludedAccessFile(filePath))
        {
            return;
        }

        var invocation = (InvocationExpressionSyntax)context.Node;
        var invokedName = GetInvokedMethodName(invocation);
        if (!string.Equals(invokedName, "EvaluateResourceAccessAsync", StringComparison.Ordinal)
            && !string.Equals(invokedName, "IsResourceAccessibleAsync", StringComparison.Ordinal))
        {
            return;
        }

        var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
        if (!IsAccessPolicyHelperMethod(invocation, method))
        {
            return;
        }

        if (IsAllowedAccessCheckSite(invocation, context))
        {
            return;
        }

        var memberName = context.ContainingSymbol?.Name ?? "(unknown)";
        var targetName = method?.Name ?? invokedName!;
        context.ReportDiagnostic(
            Diagnostic.Create(MissingFieldMaskRule, invocation.GetLocation(), memberName, targetName));
    }

    private static bool IsExcludedAccessFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath!.Replace('\\', '/');
        return normalized.EndsWith("/AccessPolicyHelpers.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/CallerVisibleSchema.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAccessPolicyHelperMethod(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        var typeName = method?.ContainingType?.Name ?? GetReceiverTypeOrIdentifierName(invocation);
        return string.Equals(typeName, "AccessPolicyHelpers", StringComparison.Ordinal);
    }

    private static bool IsAllowedAccessCheckSite(InvocationExpressionSyntax invocation, SyntaxNodeAnalysisContext context)
    {
        var containingType = context.ContainingSymbol?.ContainingType;
        if (containingType is not null
            && (string.Equals(containingType.Name, "AccessPolicyHelpers", StringComparison.Ordinal)
                || string.Equals(containingType.Name, "CallerVisibleSchema", StringComparison.Ordinal)
                || RasterOnlyTypeAllowlist.Contains(containingType.Name)
                || HasAttributeNamed(containingType, ChecksFieldMaskAttributeName)))
        {
            return true;
        }

        if (context.ContainingSymbol is not null && HasAttributeNamed(context.ContainingSymbol, ChecksFieldMaskAttributeName))
        {
            return true;
        }

        if (HasAllowCommentOnNodeOrStatement(invocation, MissingFieldMaskDiagnosticId))
        {
            return true;
        }

        var methodBody = FindEnclosingMethodBody(invocation);
        return methodBody is not null && MethodChecksFieldMask(methodBody, context);
    }

    private static SyntaxNode? FindEnclosingMethodBody(SyntaxNode node)
    {
        var current = node.Parent;
        while (current is not null)
        {
            if (current is BaseMethodDeclarationSyntax method)
            {
                return (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression;
            }

            if (current is LocalFunctionStatementSyntax localFn)
            {
                return (SyntaxNode?)localFn.Body ?? localFn.ExpressionBody?.Expression;
            }

            current = current.Parent;
        }

        return null;
    }

    private static bool MethodChecksFieldMask(SyntaxNode body, SyntaxNodeAnalysisContext context)
    {
        foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (IsFieldMaskCheckCall(invocation, method))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFieldMaskCheckCall(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        var methodName = method?.Name ?? GetInvokedMethodName(invocation);
        var typeName = method?.ContainingType?.Name ?? GetReceiverTypeOrIdentifierName(invocation);

        if (string.Equals(typeName, "CallerVisibleSchema", StringComparison.Ordinal))
        {
            return string.Equals(methodName, "HideMaskedFieldsUnlessRefusedAsync", StringComparison.Ordinal)
                || string.Equals(methodName, "HideMaskedFieldsAsync", StringComparison.Ordinal);
        }

        if (string.Equals(typeName, "GeoServicesWithheldFields", StringComparison.Ordinal))
        {
            return string.Equals(methodName, "HideMaskedFieldsAsync", StringComparison.Ordinal);
        }

        return string.Equals(typeName, "IFieldMaskSource", StringComparison.Ordinal)
            && string.Equals(methodName, "ResolveAsync", StringComparison.Ordinal);
    }

    private static bool HasAttributeNamed(ISymbol symbol, string attributeName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            var name = attribute.AttributeClass?.Name;
            if (string.Equals(name, attributeName, StringComparison.Ordinal)
                || string.Equals(name, attributeName + "Attribute", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAllowCommentOnNodeOrStatement(SyntaxNode node, string diagnosticId)
    {
        if (HasAllowComment(node, diagnosticId))
        {
            return true;
        }

        var statement = node.FirstAncestorOrSelf<StatementSyntax>();
        if (statement is not null && HasAllowComment(statement, diagnosticId))
        {
            return true;
        }

        var member = node.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        return member is not null && HasAllowComment(member, diagnosticId);
    }

    private static bool HasAllowComment(SyntaxNode node, string diagnosticId)
    {
        var marker = "honua-allow: " + diagnosticId;
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (TriviaHasAllowReason(trivia, marker))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TriviaHasAllowReason(SyntaxTrivia trivia, string marker)
    {
        if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
            && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
        {
            return false;
        }

        var text = trivia.ToString();
        var index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var remainder = text.Substring(index + marker.Length).Trim();
        return remainder.Length > 0 && !string.Equals(remainder, "*/", StringComparison.Ordinal);
    }

    private static bool IsSameFunctionBody(SyntaxNode node)
        => node is not AnonymousFunctionExpressionSyntax
            and not LocalFunctionStatementSyntax;

    private static bool IsUnconditionalCatchNode(SyntaxNode node)
        => node is not IfStatementSyntax
            and not ElseClauseSyntax
            and not SwitchStatementSyntax
            and not SwitchExpressionSyntax
            and not ConditionalExpressionSyntax
            and not AnonymousFunctionExpressionSyntax
            and not LocalFunctionStatementSyntax;

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax paren)
        {
            expression = paren.Expression;
        }

        return expression;
    }

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
            SimpleNameSyntax simpleName => simpleName.Identifier.Text,
            _ => null,
        };

    private static string? GetReceiverTypeOrIdentifierName(InvocationExpressionSyntax invocation)
        => invocation.Expression is MemberAccessExpressionSyntax memberAccess
            ? memberAccess.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                MemberAccessExpressionSyntax inner => inner.Name.Identifier.Text,
                _ => null,
            }
            : null;

    private readonly struct CatchAnalysisScope
    {
        public CatchAnalysisScope(
            CatchClauseSyntax catchClause,
            TryStatementSyntax tryStatement,
            SyntaxNodeAnalysisContext context)
        {
            CatchClause = catchClause;
            TryStatement = tryStatement;
            Context = context;
        }

        public CatchClauseSyntax CatchClause { get; }
        public TryStatementSyntax TryStatement { get; }
        public SyntaxNodeAnalysisContext Context { get; }
    }
}
