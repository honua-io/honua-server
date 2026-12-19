// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnsafeCommandTextInterpolationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0002";

    // Canonical identifier/literal quoting and qualification helper method names.
    private static readonly ImmutableHashSet<string> SafeHoleHelperNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "QuoteIdentifier",
            "QuoteQualifiedIdentifier",
            "QuoteTableName",
            "QuoteQualifiedName",
            "QuoteLiteral",
            "FormatIdentifier",
            "EscapeIdentifier",
            "QualifyTable",
            "ValidateAndQuote");

    // Allowlisted internal SQL-fragment builder types verified during the GA SQL interpolation audit.
    private static readonly ImmutableHashSet<string> SafeSqlBuilderTypeNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "RasterBlockSql",
            "DatumTransformSql",
            "GeometryRepairSql",
            "DatumSamplePointSql",
            "RasterGridFrameSql",
            "RasterCorrectedNearestSql",
            "RasterMosaicSql",
            "RasterTileProvenanceSql",
            "RasterWebMercatorSql");

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Interpolated expression assigned to CommandText without an allowlisted SQL helper",
        messageFormat: "CommandText interpolates '{0}' directly. Use a SQL parameter (including for LIMIT/OFFSET) or an allowlisted quoting/SQL-builder helper (e.g., SqlIdentifier.QuoteIdentifier).",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description:
            "Assigning an interpolated string directly to DbCommand.CommandText or passing one to a DbCommand " +
            "constructor risks SQL injection, unquoted-identifier bugs, or unparameterized LIMIT/OFFSET clauses. " +
            "Pass runtime values (including numeric limits) as parameters, use compile-time constants, or wrap " +
            "identifiers with canonical quoting helpers.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(
            AnalyzeAssignment,
            SyntaxKind.SimpleAssignmentExpression,
            SyntaxKind.AddAssignmentExpression);
        context.RegisterSyntaxNodeAction(
            AnalyzeObjectCreation,
            SyntaxKind.ObjectCreationExpression,
            SyntaxKind.ImplicitObjectCreationExpression);
    }

    private static void AnalyzeAssignment(SyntaxNodeAnalysisContext context)
    {
        var assignment = (AssignmentExpressionSyntax)context.Node;
        if (!IsCommandTextTarget(assignment.Left))
        {
            return;
        }

        if (!IsDbCommandCommandText(context.SemanticModel.GetSymbolInfo(assignment.Left, context.CancellationToken).Symbol))
        {
            return;
        }

        InspectSqlExpression(assignment.Right, context);
    }

    private static void AnalyzeObjectCreation(SyntaxNodeAnalysisContext context)
    {
        var creation = (BaseObjectCreationExpressionSyntax)context.Node;
        if (creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0)
        {
            return;
        }

        var firstArg = creation.ArgumentList.Arguments[0].Expression;
        if (!ContainsInterpolatedString(firstArg))
        {
            return;
        }

        if (context.SemanticModel.GetSymbolInfo(creation, context.CancellationToken).Symbol is not IMethodSymbol ctor)
        {
            return;
        }

        if (!InheritsFromDbCommand(ctor.ContainingType))
        {
            return;
        }

        if (ctor.Parameters.Length == 0
            || ctor.Parameters[0].Type.SpecialType != SpecialType.System_String)
        {
            return;
        }

        InspectSqlExpression(firstArg, context);
    }

    private static void InspectSqlExpression(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        expression = UnwrapParentheses(expression);
        switch (expression)
        {
            case InterpolatedStringExpressionSyntax interpolated:
                InspectInterpolatedSql(interpolated, context);
                break;
            case ConditionalExpressionSyntax conditional:
                InspectSqlExpression(conditional.WhenTrue, context);
                InspectSqlExpression(conditional.WhenFalse, context);
                break;
            case SwitchExpressionSyntax switchExpression:
                foreach (var arm in switchExpression.Arms)
                {
                    InspectSqlExpression(arm.Expression, context);
                }
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                InspectSqlExpression(binary.Left, context);
                InspectSqlExpression(binary.Right, context);
                break;
        }
    }

    private static void InspectInterpolatedSql(
        InterpolatedStringExpressionSyntax interpolated,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var content in interpolated.Contents)
        {
            if (content is not InterpolationSyntax interpolation
                || IsSafeHole(interpolation.Expression, context.SemanticModel, context.CancellationToken))
            {
                continue;
            }

            context.ReportDiagnostic(
                Diagnostic.Create(Rule, interpolation.Expression.GetLocation(), interpolation.Expression.ToString()));
        }
    }

    private static bool ContainsInterpolatedString(ExpressionSyntax expression)
    {
        expression = UnwrapParentheses(expression);
        return expression switch
        {
            InterpolatedStringExpressionSyntax => true,
            ConditionalExpressionSyntax conditional =>
                ContainsInterpolatedString(conditional.WhenTrue) || ContainsInterpolatedString(conditional.WhenFalse),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) =>
                ContainsInterpolatedString(binary.Left) || ContainsInterpolatedString(binary.Right),
            SwitchExpressionSyntax => true,
            _ => false,
        };
    }

    private static bool IsCommandTextTarget(ExpressionSyntax left)
        => left switch
        {
            MemberAccessExpressionSyntax memberAccess =>
                string.Equals(memberAccess.Name.Identifier.Text, "CommandText", StringComparison.Ordinal),
            IdentifierNameSyntax identifier =>
                string.Equals(identifier.Identifier.Text, "CommandText", StringComparison.Ordinal),
            _ => false,
        };

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    private static bool IsDbCommandCommandText(ISymbol? symbol)
    {
        if (symbol is not IPropertySymbol property
            || !string.Equals(property.Name, "CommandText", StringComparison.Ordinal))
        {
            return false;
        }

        return InheritsFromDbCommand(property.ContainingType);
    }

    private static bool InheritsFromDbCommand(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        var current = type;
        while (current is not null)
        {
            var name = current.ToDisplayString();
            if (string.Equals(name, "System.Data.Common.DbCommand", StringComparison.Ordinal)
                || string.Equals(name, "System.Data.IDbCommand", StringComparison.Ordinal))
            {
                return true;
            }

            current = current.BaseType;
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (string.Equals(iface.ToDisplayString(), "System.Data.IDbCommand", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeHole(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        expression = UnwrapParentheses(expression);

        if (semanticModel.GetConstantValue(expression, cancellationToken).HasValue)
        {
            return true;
        }

        if (IsSafeSymbolHole(semanticModel.GetSymbolInfo(expression, cancellationToken).Symbol))
        {
            return true;
        }

        return expression is InvocationExpressionSyntax invocation
            && IsSafeInvocationHole(invocation, semanticModel, cancellationToken);
    }

    private static bool IsSafeSymbolHole(ISymbol? symbol)
    {
        if (symbol is IFieldSymbol field)
        {
            return field.IsConst || field.IsReadOnly;
        }

        if (symbol is ILocalSymbol local)
        {
            return local.IsConst;
        }

        if (symbol is IPropertySymbol property)
        {
            if (SafeSqlBuilderTypeNames.Contains(property.ContainingType?.Name ?? string.Empty))
            {
                return true;
            }

            return (property.IsReadOnly || property.SetMethod?.IsInitOnly == true)
                && string.Equals(property.Name, "QualifiedTable", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsSafeInvocationHole(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method)
        {
            return false;
        }

        if (SafeHoleHelperNames.Contains(method.Name)
            || SafeSqlBuilderTypeNames.Contains(method.ContainingType?.Name ?? string.Empty))
        {
            return true;
        }

        // Allow JobStoreDatabase.Table("constant_name") / Database.Table("constant_name") when args are constant.
        return string.Equals(method.Name, "Table", StringComparison.Ordinal)
            && AllArgumentsAreConstant(invocation, semanticModel, cancellationToken);
    }

    private static bool AllArgumentsAreConstant(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (invocation.ArgumentList.Arguments.Count == 0)
        {
            return false;
        }

        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (!semanticModel.GetConstantValue(argument.Expression, cancellationToken).HasValue)
            {
                return false;
            }
        }

        return true;
    }
}
