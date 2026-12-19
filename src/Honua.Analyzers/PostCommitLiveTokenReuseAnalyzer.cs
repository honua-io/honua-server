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
public sealed class PostCommitLiveTokenReuseAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0004";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Live CancellationToken reused after transaction commit",
        messageFormat: "CancellationToken '{0}' is reused in '{1}' after committing a database transaction. Pass CancellationToken.None (or handle post-commit failure separately) so cancellation cannot report a committed operation as failed.",
        category: "Honua.DataIntegrity",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description:
            "After DbTransaction.CommitSafelyAsync or CommitAsync succeeds, reusing the caller's live " +
            "CancellationToken for subsequent cache notifications, outbox pokes, or read-backs allows " +
            "client disconnect to throw OperationCanceledException for an already-committed operation.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeBlock, SyntaxKind.Block);
    }

    private static void AnalyzeBlock(SyntaxNodeAnalysisContext context)
    {
        var block = (BlockSyntax)context.Node;
        var statements = block.Statements;
        for (var i = 0; i < statements.Count - 1; i++)
        {
            var commitToken = FindCommitLiveToken(statements[i], context.SemanticModel, context.CancellationToken);
            if (commitToken is null)
            {
                continue;
            }

            // Inspect only subsequent sibling statements in the same block so mutually exclusive
            // branches and catch/finally handlers do not produce false positives.
            for (var j = i + 1; j < statements.Count; j++)
            {
                foreach (var invocation in statements[j].DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (IsIgnoredPostCommitCall(invocation))
                    {
                        continue;
                    }

                    if (!UsesTokenArgument(invocation, commitToken, context.SemanticModel, context.CancellationToken))
                    {
                        continue;
                    }

                    var invokedName = GetInvokedMethodName(invocation) ?? invocation.Expression.ToString();
                    context.ReportDiagnostic(
                        Diagnostic.Create(Rule, invocation.GetLocation(), commitToken.Name, invokedName));
                }
            }
        }
    }

    private static ISymbol? FindCommitLiveToken(
        StatementSyntax statement,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        // Do not descend into nested blocks/lambdas/local functions for the commit statement itself.
        foreach (var node in statement.DescendantNodesAndSelf(n =>
            n is not BlockSyntax
            and not AnonymousFunctionExpressionSyntax
            and not LocalFunctionStatementSyntax))
        {
            if (node is not InvocationExpressionSyntax invocation)
            {
                continue;
            }

            var methodName = GetInvokedMethodName(invocation);
            if (!string.Equals(methodName, "CommitSafelyAsync", StringComparison.Ordinal)
                && !string.Equals(methodName, "CommitAsync", StringComparison.Ordinal))
            {
                continue;
            }

            if (invocation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            // CommitSafelyAsync(this DbTransaction, CancellationToken) resolves as a single-arg call
            // in instance form or two-arg in static form; take the last argument that is a CancellationToken.
            if (semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method
                || !IsDbTransactionCommitMethod(method))
            {
                continue;
            }

            var tokenArg = invocation.ArgumentList.Arguments[invocation.ArgumentList.Arguments.Count - 1].Expression;
            var symbol = semanticModel.GetSymbolInfo(tokenArg, cancellationToken).Symbol;
            if (symbol is not (IParameterSymbol or ILocalSymbol))
            {
                continue;
            }

            if (!IsCancellationTokenType(semanticModel.GetTypeInfo(tokenArg, cancellationToken).Type))
            {
                continue;
            }

            return symbol;
        }

        return null;
    }

    private static bool IsDbTransactionCommitMethod(IMethodSymbol method)
    {
        if (string.Equals(method.Name, "CommitSafelyAsync", StringComparison.Ordinal))
        {
            return method.Parameters.Length > 0
                && InheritsFromDbTransaction(method.ReducedFrom?.Parameters[0].Type ?? method.ReceiverType ?? method.Parameters[0].Type);
        }

        if (string.Equals(method.Name, "CommitAsync", StringComparison.Ordinal))
        {
            return InheritsFromDbTransaction(method.ContainingType);
        }

        return false;
    }

    private static bool InheritsFromDbTransaction(ITypeSymbol? type)
    {
        while (type is not null)
        {
            if (string.Equals(type.ToDisplayString(), "System.Data.Common.DbTransaction", StringComparison.Ordinal))
            {
                return true;
            }

            type = type.BaseType;
        }

        return false;
    }

    private static bool IsIgnoredPostCommitCall(InvocationExpressionSyntax invocation)
    {
        var name = GetInvokedMethodName(invocation);
        return string.Equals(name, "CommitSafelyAsync", StringComparison.Ordinal)
            || string.Equals(name, "CommitAsync", StringComparison.Ordinal)
            || string.Equals(name, "RollbackAsync", StringComparison.Ordinal);
    }

    private static bool UsesTokenArgument(
        InvocationExpressionSyntax invocation,
        ISymbol commitToken,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var argSymbol = semanticModel.GetSymbolInfo(argument.Expression, cancellationToken).Symbol;
            if (SymbolEqualityComparer.Default.Equals(argSymbol, commitToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCancellationTokenType(ITypeSymbol? type)
        => string.Equals(type?.ToDisplayString(), "System.Threading.CancellationToken", StringComparison.Ordinal);

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
            IdentifierNameSyntax identifier => identifier.Identifier.Text,
            _ => null,
        };
}
