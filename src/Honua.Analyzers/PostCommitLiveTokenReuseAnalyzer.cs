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
        var lookup = new SemanticLookup(context.SemanticModel, context.CancellationToken);
        for (var i = 0; i < statements.Count - 1; i++)
        {
            if (FindCommitLiveToken(statements[i], in lookup) is not { } commitToken)
            {
                continue;
            }

            var reuseLookup = new TokenReuseLookup(commitToken, in lookup);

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

                    if (!UsesTokenArgument(invocation, in reuseLookup))
                    {
                        continue;
                    }

                    var invokedName = GetInvokedMethodName(invocation) ?? invocation.Expression.ToString();
                    context.ReportDiagnostic(
                        Diagnostic.Create(Rule, invocation.GetLocation(), commitToken.DisplayName, invokedName));
                }
            }
        }
    }

    private static CommitTokenReference? FindCommitLiveToken(
        StatementSyntax statement,
        in SemanticLookup lookup)
    {
        if (statement is TryStatementSyntax tryStatement)
        {
            return FindTryBlockCommitLiveToken(tryStatement, in lookup);
        }

        // Do not descend into nested blocks, branches, exception handlers, loops, lambdas, or
        // local functions so mutually exclusive commits never taint subsequent sibling statements.
        foreach (var node in statement.DescendantNodesAndSelf(IsUnconditionalCommitNode))
        {
            if (node is InvocationExpressionSyntax invocation
                && TryGetCommitLiveToken(invocation, in lookup) is { } token)
            {
                return token;
            }
        }

        return null;
    }

    private static CommitTokenReference? FindTryBlockCommitLiveToken(
        TryStatementSyntax tryStatement,
        in SemanticLookup lookup)
    {
        var statements = tryStatement.Block.Statements;
        for (var i = 0; i < statements.Count; i++)
        {
            if (AlwaysExitsBlock(statements[i]))
            {
                return null;
            }

            if (FindCommitLiveToken(statements[i], in lookup) is not { } token)
            {
                continue;
            }

            for (var j = i + 1; j < statements.Count; j++)
            {
                if (AlwaysExitsBlock(statements[j]))
                {
                    return null;
                }
            }

            return token;
        }

        return null;
    }

    private static bool AlwaysExitsBlock(StatementSyntax statement)
        => statement is ReturnStatementSyntax
            or ThrowStatementSyntax
            or BreakStatementSyntax
            or ContinueStatementSyntax;

    private static bool IsUnconditionalCommitNode(SyntaxNode node)
        => node is not BlockSyntax
            and not IfStatementSyntax
            and not ElseClauseSyntax
            and not SwitchStatementSyntax
            and not SwitchExpressionSyntax
            and not ConditionalExpressionSyntax
            and not TryStatementSyntax
            and not CatchClauseSyntax
            and not FinallyClauseSyntax
            and not ForStatementSyntax
            and not ForEachStatementSyntax
            and not WhileStatementSyntax
            and not DoStatementSyntax
            and not AnonymousFunctionExpressionSyntax
            and not LocalFunctionStatementSyntax;

    private static CommitTokenReference? TryGetCommitLiveToken(
        InvocationExpressionSyntax invocation,
        in SemanticLookup lookup)
    {
        var methodName = GetInvokedMethodName(invocation);
        if (!string.Equals(methodName, "CommitSafelyAsync", StringComparison.Ordinal)
            && !string.Equals(methodName, "CommitAsync", StringComparison.Ordinal))
        {
            return null;
        }

        if (invocation.ArgumentList.Arguments.Count == 0)
        {
            return null;
        }

        if (lookup.SemanticModel.GetSymbolInfo(invocation, lookup.CancellationToken).Symbol is not IMethodSymbol method
            || !IsDbTransactionCommitMethod(method))
        {
            return null;
        }

        var tokenArg = FindCancellationTokenArgument(invocation.ArgumentList, method, in lookup);
        if (tokenArg is null || !IsCancellationTokenType(lookup.SemanticModel.GetTypeInfo(tokenArg, lookup.CancellationToken).Type))
        {
            return null;
        }

        var unwrapped = UnwrapTokenExpression(tokenArg);
        var symbol = lookup.SemanticModel.GetSymbolInfo(unwrapped, lookup.CancellationToken).Symbol;
        if (!IsLiveTokenSymbol(symbol))
        {
            return null;
        }

        return CreateTokenReference(symbol!, unwrapped);
    }

    private static ExpressionSyntax? FindCancellationTokenArgument(
        ArgumentListSyntax argumentList,
        IMethodSymbol method,
        in SemanticLookup lookup)
    {
        for (var i = 0; i < argumentList.Arguments.Count; i++)
        {
            var argument = argumentList.Arguments[i];
            var parameter = ResolveParameter(argument, i, method);
            var type = parameter?.Type ?? lookup.SemanticModel.GetTypeInfo(argument.Expression, lookup.CancellationToken).Type;
            if (IsCancellationTokenType(type))
            {
                return argument.Expression;
            }
        }

        return null;
    }

    private static IParameterSymbol? ResolveParameter(ArgumentSyntax argument, int index, IMethodSymbol method)
    {
        if (argument.NameColon is not null)
        {
            var name = argument.NameColon.Name.Identifier.Text;
            return method.Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
        }

        return index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    private static bool IsLiveTokenSymbol(ISymbol? symbol)
        => symbol switch
        {
            IParameterSymbol => true,
            ILocalSymbol => true,
            IPropertySymbol property => !IsCancellationTokenNone(property),
            IFieldSymbol field => !field.IsConst && !IsCancellationTokenNone(field),
            _ => false,
        };

    private static bool IsCancellationTokenNone(ISymbol symbol)
        => string.Equals(symbol.Name, "None", StringComparison.Ordinal)
            && IsCancellationTokenType(symbol.ContainingType);

    private static CommitTokenReference CreateTokenReference(ISymbol symbol, ExpressionSyntax expression)
    {
        var receiverKey = symbol is IPropertySymbol or IFieldSymbol && !symbol.IsStatic
            ? GetReceiverKey(expression)
            : null;
        return new CommitTokenReference(symbol, receiverKey, expression.ToString());
    }

    private static string GetReceiverKey(ExpressionSyntax expression)
        => UnwrapTokenExpression(expression) switch
        {
            MemberAccessExpressionSyntax access => NormalizeExpressionKey(access.Expression),
            ConditionalAccessExpressionSyntax conditional => NormalizeExpressionKey(conditional.Expression),
            _ => "this",
        };

    private static string NormalizeExpressionKey(ExpressionSyntax expression)
    {
        var key = string.Concat(UnwrapTokenExpression(expression).DescendantTokens().Select(static t => t.Text));
        return key.StartsWith("this.", StringComparison.Ordinal) ? key.Substring(5) : key;
    }

    private static ExpressionSyntax UnwrapTokenExpression(ExpressionSyntax expression)
    {
        while (true)
        {
            if (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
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
        in TokenReuseLookup lookup)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var argExpression = UnwrapTokenExpression(argument.Expression);
            var argSymbol = lookup.SemanticModel.GetSymbolInfo(argExpression, lookup.CancellationToken).Symbol;
            if (!SymbolEqualityComparer.Default.Equals(argSymbol, lookup.CommitToken.Symbol))
            {
                continue;
            }

            if (!lookup.CommitToken.IsInstanceMember
                || string.Equals(GetReceiverKey(argExpression), lookup.CommitToken.ReceiverKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct SemanticLookup
    {
        public SemanticLookup(
            SemanticModel semanticModel,
            System.Threading.CancellationToken cancellationToken)
        {
            SemanticModel = semanticModel;
            CancellationToken = cancellationToken;
        }

        public SemanticModel SemanticModel { get; }
        public System.Threading.CancellationToken CancellationToken { get; }
    }

    private readonly struct CommitTokenReference
    {
        public CommitTokenReference(ISymbol symbol, string? receiverKey, string displayName)
        {
            Symbol = symbol;
            ReceiverKey = receiverKey;
            DisplayName = displayName;
        }

        public ISymbol Symbol { get; }
        public bool IsInstanceMember => ReceiverKey is not null;
        public string? ReceiverKey { get; }
        public string DisplayName { get; }
    }

    private readonly struct TokenReuseLookup
    {
        public TokenReuseLookup(
            CommitTokenReference commitToken,
            in SemanticLookup lookup)
        {
            CommitToken = commitToken;
            SemanticModel = lookup.SemanticModel;
            CancellationToken = lookup.CancellationToken;
        }

        public CommitTokenReference CommitToken { get; }
        public SemanticModel SemanticModel { get; }
        public System.Threading.CancellationToken CancellationToken { get; }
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
