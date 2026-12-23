// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Honua.Analyzers;

// A dataset can be published as several layers, each with its own filter. Which one a read is for travels in an
// ambient scope, so this rule makes every call to a scoped member prove that the scope was entered.
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PublishedLayerScopeAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0008";

    private const string RequiresScopeAttribute = "RequiresPublishedLayerScopeAttribute";
    private const string ScopeType = "LayerDefinitionFilterScope";
    private const string ScopeEntryPrefix = "Push";
    private const string LayerParameter = "layer";

    internal static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Shared feature read or edit without a published-layer scope",
        messageFormat: "'{0}' calls '{1}' without saying which published layer it is for. Enter LayerDefinitionFilterScope.Push(layer) first (per page in an iterator), or mark '{0}' with [RequiresPublishedLayerScope].",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description:
            "A read or edit through a published layer is restricted by that layer's own filter and by no other layer's. " +
            "A call that does not name the layer cannot be restricted correctly.");

    internal static readonly DiagnosticDescriptor ContractRule = new(
        id: DiagnosticId,
        title: "Shared feature read or edit without a published-layer scope",
        messageFormat: "'{0}' requires a published-layer scope but its contract '{1}' does not say so. Mark the contract with [RequiresPublishedLayerScope].",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule, ContractRule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (!IsTestAssembly(start.Compilation.AssemblyName))
            {
                start.RegisterOperationAction(AnalyzeCall, OperationKind.Invocation, OperationKind.MethodReference);
                start.RegisterSymbolAction(AnalyzeContract, SymbolKind.Method);
            }
        });
    }

    private static bool IsTestAssembly(string? assemblyName)
        => assemblyName is null
            || assemblyName.Split('.').Any(static part =>
                part.StartsWith("Test", StringComparison.Ordinal) || part.EndsWith("Tests", StringComparison.Ordinal))
            || assemblyName.EndsWith(".Benchmarks", StringComparison.Ordinal);

    private static void AnalyzeCall(OperationAnalysisContext context)
    {
        var target = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IMethodReferenceOperation reference => reference.Method,
            _ => null
        };
        if (target is null
            || !RequiresScope(target)
            || IsDeclaredInsideScopedMember(context.ContainingSymbol)
            || EntersScopeBefore(context.Operation))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Rule,
            context.Operation.Syntax.GetLocation(),
            context.ContainingSymbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
            target.Name));
    }

    // A caller that holds only the contract cannot see a duty that is declared on the implementation.
    private static void AnalyzeContract(SymbolAnalysisContext context)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (!RequiresScope(method))
        {
            return;
        }

        var unmarkedContract = method.OverriddenMethod is { } overridden && !RequiresScope(overridden)
            ? overridden
            : ImplementedContracts(method).FirstOrDefault(static contract => !IsMarked(contract) && !IsMarked(contract.ContainingType));
        if (unmarkedContract is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ContractRule,
                method.Locations[0],
                method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
                unmarkedContract.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
        }
    }

    private static IEnumerable<IMethodSymbol> ImplementedContracts(IMethodSymbol method)
        => method.ContainingType is { TypeKind: TypeKind.Class or TypeKind.Struct } type
            ? type.AllInterfaces
                .SelectMany(static contract => contract.GetMembers().OfType<IMethodSymbol>())
                .Where(member => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), method))
            : Enumerable.Empty<IMethodSymbol>();

    private static bool RequiresScope(IMethodSymbol method)
    {
        var declared = (method.ReducedFrom ?? method).OriginalDefinition;
        for (var current = declared; current is not null; current = current.OverriddenMethod)
        {
            if (IsMarked(current) || IsMarked(current.ContainingType))
            {
                return true;
            }
        }

        return ImplementedContracts(declared).Any(static contract => IsMarked(contract) || IsMarked(contract.ContainingType));
    }

    // The helpers of a store or decorator that implements a scoped contract are only reached through that contract. Any
    // other way into the type carries the duty itself.
    private static bool IsDeclaredInsideScopedMember(ISymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingSymbol)
        {
            if (IsMarked(current) || current is IMethodSymbol member && (RequiresScope(member) || IsHelperOfScopedType(member)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHelperOfScopedType(IMethodSymbol member)
        => member.DeclaredAccessibility == Accessibility.Private
            && member.MethodKind is not (MethodKind.Constructor or MethodKind.AnonymousFunction or MethodKind.LocalFunction)
            && member.ExplicitInterfaceImplementations.IsEmpty
            && member.ContainingType.AllInterfaces.Any(IsMarked);

    private static bool IsMarked(ISymbol? symbol)
        => symbol is not null
            && symbol.GetAttributes().Any(static attribute => attribute.AttributeClass?.Name == RequiresScopeAttribute);

    private static bool EntersScopeBefore(IOperation operation)
    {
        // The rows of a stream are read when it is enumerated, which can be after the scope is left.
        if (!IsOpenedForPagedScope(operation) && OpensStream(operation) && IsReturned(operation.Syntax))
        {
            return false;
        }

        return IsReachedInsideScope(operation);
    }

    private static bool IsReachedInsideScope(IOperation operation)
    {
        var isOpenedForPagedScope = IsOpenedForPagedScope(operation);
        var insideScope = false;
        SyntaxNode child = operation.Syntax;
        for (var node = child.Parent; node is not null && node is not TypeDeclarationSyntax; child = node, node = node.Parent)
        {
            var scopeChange = ScopeChangeBefore(child, node, operation.SemanticModel);

            // The innermost scope is the one the call runs in, so clearing it undoes the scopes around it.
            if (scopeChange == false && !insideScope)
            {
                return false;
            }

            insideScope |= scopeChange == true;

            // An ambient value set inside an iterator is gone after its first yield.
            if (insideScope && !ContainsYield(node))
            {
                return true;
            }

            if (isOpenedForPagedScope && IsFunction(node))
            {
                return true;
            }

            insideScope &= !IsFunction(node);
            if (IsFunction(node) && !RunsWhereItIsWritten(node))
            {
                return false;
            }
        }

        return insideScope;
    }

    private static bool? ScopeChangeBefore(SyntaxNode child, SyntaxNode parent, SemanticModel? model)
        => parent switch
        {
            BlockSyntax block => LastScopeChange(block.Statements, child, model),
            SwitchSectionSyntax section => LastScopeChange(section.Statements, child, model),
            UsingStatementSyntax statement when statement.Statement == child =>
                ScopeChange(statement.Expression, model) ?? ScopeChange(statement.Declaration, model),
            _ => null
        };

    private static bool IsOpenedForPagedScope(IOperation operation)
        => operation.Syntax.Ancestors().FirstOrDefault(IsFunction)
            is AnonymousFunctionExpressionSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax entry } }
            && IsScopeEntry(entry, operation.SemanticModel);

    private static bool OpensStream(IOperation operation)
        => operation is IInvocationOperation { TargetMethod.ReturnType.OriginalDefinition: { Name: "IAsyncEnumerable" } };

    private static bool IsReturned(SyntaxNode expression)
    {
        for (var node = expression.Parent; node is not null; node = node.Parent)
        {
            switch (node)
            {
                case AwaitExpressionSyntax or CommonForEachStatementSyntax:
                    return false;
                case ReturnStatementSyntax or ArrowExpressionClauseSyntax or AnonymousFunctionExpressionSyntax:
                    return true;
                case VariableDeclaratorSyntax variable:
                    return IsReturnedByName(variable, variable.Identifier.ValueText);
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax assigned }:
                    return IsReturnedByName(node, assigned.Identifier.ValueText);
                case StatementSyntax:
                    return false;
            }
        }

        return false;
    }

    private static bool IsReturnedByName(SyntaxNode assignment, string variable)
        => assignment.Ancestors().FirstOrDefault(IsFunction) is { } function
            && function.DescendantNodes().OfType<ReturnStatementSyntax>()
                .SelectMany(static statement => statement.DescendantNodes().OfType<IdentifierNameSyntax>())
                .Any(name => name.Identifier.ValueText == variable
                    && !name.Ancestors().TakeWhile(static node => node is not StatementSyntax).Any(static node => node is AwaitExpressionSyntax));

    // A function handed to a call is taken to run during that call. One that is returned, stored or declared by name can
    // run later. A receiver that keeps the function, and a scope disposed before its block ends, are not seen here.
    private static bool RunsWhereItIsWritten(SyntaxNode function)
        => function is AnonymousFunctionExpressionSyntax { Parent: ArgumentSyntax };

    private static bool? LastScopeChange(SyntaxList<StatementSyntax> statements, SyntaxNode call, SemanticModel? model)
        => statements
            .TakeWhile(statement => statement != call)
            .OfType<LocalDeclarationStatementSyntax>()
            .Where(static statement => statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            .Select(statement => ScopeChange(statement.Declaration, model))
            .LastOrDefault(static change => change is not null);

    private static bool? ScopeChange(VariableDeclarationSyntax? declaration, SemanticModel? model)
        => declaration?.Variables
            .Select(variable => ScopeChange(variable.Initializer?.Value, model))
            .LastOrDefault(static change => change is not null);

    private static bool IsScopeEntry(ExpressionSyntax? expression, SemanticModel? model) => ScopeChange(expression, model) == true;

    // True when the expression names the layer that later calls are for, false when it names none, null when it is no scope.
    private static bool? ScopeChange(ExpressionSyntax? expression, SemanticModel? model)
        => expression switch
        {
            ConditionalExpressionSyntax choice => (ScopeChange(choice.WhenTrue, model), ScopeChange(choice.WhenFalse, model)) switch
            {
                (null, null) => null,
                var (whenTrue, whenFalse) => whenTrue == true && whenFalse == true
            },
            InvocationExpressionSyntax => model?.GetOperation(expression) is IInvocationOperation entry
                && entry.TargetMethod.ContainingType.Name == ScopeType
                && entry.TargetMethod.Name.StartsWith(ScopeEntryPrefix, StringComparison.Ordinal)
                    ? !entry.Arguments.Any(NamesNoLayer)
                    : null,
            _ => null
        };

    private static bool NamesNoLayer(IArgumentOperation argument)
        => argument.Parameter?.Name == LayerParameter && argument.Value.ConstantValue is { HasValue: true, Value: null };

    private static bool IsFunction(SyntaxNode node)
        => node is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax or AccessorDeclarationSyntax;

    private static bool ContainsYield(SyntaxNode code)
        => code.DescendantNodes(node => node == code || !IsFunction(node)).OfType<YieldStatementSyntax>().Any();
}
