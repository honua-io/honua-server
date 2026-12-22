// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnsafeCommandTextInterpolationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0002";

    private static readonly SymbolDisplayFormat FullTypeNameFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    // Canonical identifier/literal quoting and qualification helpers qualified by full type name.
    private static readonly ImmutableDictionary<string, ImmutableHashSet<string>> SafeHoleHelpers =
        ImmutableDictionary.CreateRange(
            StringComparer.Ordinal,
            new[]
            {
                HelperEntry("Honua.Core.Queries.Filters.SqlIdentifier", "QuoteIdentifier"),
                HelperEntry("Honua.ControlPlane.JobStoreDatabase", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Postgres.Features.Infrastructure.SchemaSearchPath", "ValidateAndQuote", "QualifyTable"),
                HelperEntry("Honua.Db.Postgres.Queries.Filters.PostgresSqlDialect", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Postgres.Queries.Filters.PostgresSqlFilterTranslator", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Postgres.Features.Infrastructure.PostgresSessionSettingsVerificationService", "QuoteIdentifier"),
                HelperEntry("Honua.Db.SqlServer.Queries.Filters.SqlServerSqlDialect", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Oracle.Queries.Filters.OracleSqlDialect", "QuoteIdentifier"),
                HelperEntry("Honua.Db.MySql.Queries.Filters.MySqlSqlDialect", "QuoteIdentifier", "QuoteLiteral"),
                HelperEntry("Honua.Db.Redshift.Queries.Filters.RedshiftSqlDialect", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Snowflake.Queries.Filters.SnowflakeSqlDialect", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Databricks.Queries.Filters.DatabricksSqlDialect", "QuoteIdentifier", "QuoteLiteral"),
                HelperEntry("Honua.Db.DuckDB.Queries.Filters.DuckDbSqlDialect", "QuoteIdentifier", "QuoteLiteral"),
                HelperEntry("Honua.Db.DuckDB.Features.Infrastructure.DuckDBExternalSourceSql", "QuoteIdentifier", "QuoteLiteral"),
                HelperEntry("Honua.Geocoding.Features.Geocoding.Providers.LocalPostgisGeocodeProvider", "QuoteIdentifier"),
                HelperEntry("Honua.Db.Postgres.Features.Admin.PostgreSqlLayerPublishingService", "QuoteLiteral"),
            });

    private static readonly ImmutableHashSet<string> SafeTableReceiverTypes =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "Honua.ControlPlane.JobStoreDatabase");

    // Allowlisted internal SQL-fragment builder types verified during the GA SQL interpolation audit.
    private static readonly ImmutableHashSet<string> SafeSqlBuilderTypes =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "Honua.Db.Postgres.Features.Raster.RasterBlockSql",
            "Honua.Db.Postgres.Features.FeatureStore.Services.DatumTransformSql",
            "Honua.Db.Postgres.Features.Geometry.GeometryRepairSql",
            "Honua.Db.Postgres.Features.Raster.DatumSamplePointSql",
            "Honua.Db.Postgres.Features.Raster.RasterGridFrameSql",
            "Honua.Db.Postgres.Features.Raster.RasterCorrectedNearestSql",
            "Honua.Db.Postgres.Features.Raster.RasterMosaicSql",
            "Honua.Db.Postgres.Features.Raster.RasterTileProvenanceSql",
            "Honua.Db.Postgres.Features.Raster.RasterWebMercatorSql");

    private static KeyValuePair<string, ImmutableHashSet<string>> HelperEntry(string fullTypeName, params string[] methodNames)
        => new(fullTypeName, methodNames.ToImmutableHashSet(StringComparer.Ordinal));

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
        context.RegisterCompilationStartAction(compilationContext =>
        {
            var reportedLocations = new ConcurrentDictionary<Location, byte>();
            compilationContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeAssignment(nodeContext, reportedLocations),
                SyntaxKind.SimpleAssignmentExpression,
                SyntaxKind.AddAssignmentExpression);
            compilationContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeObjectCreation(nodeContext, reportedLocations),
                SyntaxKind.ObjectCreationExpression,
                SyntaxKind.ImplicitObjectCreationExpression);
        });
    }

    private static void AnalyzeAssignment(SyntaxNodeAnalysisContext context, ConcurrentDictionary<Location, byte> reportedLocations)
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

        InspectSqlExpression(
            assignment.Right,
            context,
            reportedLocations,
            flagNonConstantOperand: assignment.IsKind(SyntaxKind.AddAssignmentExpression),
            visitedLocals: new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
    }

    private static void AnalyzeObjectCreation(SyntaxNodeAnalysisContext context, ConcurrentDictionary<Location, byte> reportedLocations)
    {
        var creation = (BaseObjectCreationExpressionSyntax)context.Node;
        if (creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0)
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

        var commandTextArgument = FindCommandTextArgument(creation.ArgumentList, ctor);
        if (commandTextArgument is null)
        {
            return;
        }

        InspectSqlExpression(
            commandTextArgument,
            context,
            reportedLocations,
            flagNonConstantOperand: false,
            visitedLocals: new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
    }

    private static ExpressionSyntax? FindCommandTextArgument(ArgumentListSyntax argumentList, IMethodSymbol ctor)
    {
        for (var i = 0; i < argumentList.Arguments.Count; i++)
        {
            var argument = argumentList.Arguments[i];
            IParameterSymbol? parameter = null;
            if (argument.NameColon is not null)
            {
                var name = argument.NameColon.Name.Identifier.Text;
                parameter = ctor.Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
            }
            else if (i < ctor.Parameters.Length)
            {
                parameter = ctor.Parameters[i];
            }

            if (parameter is not null && IsCommandTextParameter(parameter))
            {
                return argument.Expression;
            }
        }

        return null;
    }

    private static bool IsCommandTextParameter(IParameterSymbol parameter)
        => parameter.Type.SpecialType == SpecialType.System_String
            && (parameter.Ordinal == 0
                || string.Equals(parameter.Name, "cmdText", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameter.Name, "commandText", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameter.Name, "sql", StringComparison.OrdinalIgnoreCase));

    private static void InspectSqlExpression(
        ExpressionSyntax expression,
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<Location, byte> reportedLocations,
        bool flagNonConstantOperand,
        HashSet<ILocalSymbol> visitedLocals)
    {
        expression = UnwrapParentheses(expression);
        switch (expression)
        {
            case InterpolatedStringExpressionSyntax interpolated:
                InspectInterpolatedSql(interpolated, context, reportedLocations);
                break;
            case ConditionalExpressionSyntax conditional:
                InspectSqlExpression(conditional.WhenTrue, context, reportedLocations, flagNonConstantOperand, visitedLocals);
                InspectSqlExpression(conditional.WhenFalse, context, reportedLocations, flagNonConstantOperand, visitedLocals);
                break;
            case SwitchExpressionSyntax switchExpression:
                foreach (var arm in switchExpression.Arms)
                {
                    InspectSqlExpression(arm.Expression, context, reportedLocations, flagNonConstantOperand, visitedLocals);
                }
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                InspectSqlExpression(binary.Left, context, reportedLocations, flagNonConstantOperand: true, visitedLocals);
                InspectSqlExpression(binary.Right, context, reportedLocations, flagNonConstantOperand: true, visitedLocals);
                break;
            case InvocationExpressionSyntax invocation:
                InspectInvocationSql(invocation, context, reportedLocations, flagNonConstantOperand, visitedLocals);
                break;
            case IdentifierNameSyntax identifier:
                InspectIdentifierSql(identifier, context, reportedLocations, flagNonConstantOperand, visitedLocals);
                break;
            default:
                if (flagNonConstantOperand
                    && !IsSafeHole(expression, context.SemanticModel, context.CancellationToken))
                {
                    ReportUnsafe(expression, context, reportedLocations);
                }
                break;
        }
    }

    private static void InspectInvocationSql(
        InvocationExpressionSyntax invocation,
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<Location, byte> reportedLocations,
        bool flagNonConstantOperand,
        HashSet<ILocalSymbol> visitedLocals)
    {
        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is IMethodSymbol method
            && IsFormattingInvocation(method, out var skipFormatProvider, out var skipInitialBuffer))
        {
            for (var i = 0; i < invocation.ArgumentList.Arguments.Count; i++)
            {
                var arg = invocation.ArgumentList.Arguments[i];
                if (skipFormatProvider && i == 0 && IsFormatProvider(arg.Expression, context))
                {
                    continue;
                }

                if (skipInitialBuffer && i == 1)
                {
                    continue;
                }

                InspectSqlExpression(arg.Expression, context, reportedLocations, flagNonConstantOperand: true, visitedLocals);
            }

            return;
        }

        if (flagNonConstantOperand
            && !IsSafeHole(invocation, context.SemanticModel, context.CancellationToken))
        {
            ReportUnsafe(invocation, context, reportedLocations);
        }
    }

    private static bool IsFormattingInvocation(IMethodSymbol method, out bool skipFormatProvider, out bool skipInitialBuffer)
    {
        skipFormatProvider = false;
        skipInitialBuffer = false;
        if (method.ContainingType?.SpecialType == SpecialType.System_String)
        {
            if (string.Equals(method.Name, "Format", StringComparison.Ordinal))
            {
                skipFormatProvider = true;
                return true;
            }

            if (string.Equals(method.Name, "Create", StringComparison.Ordinal))
            {
                skipFormatProvider = true;
                skipInitialBuffer = IsCharSpanParameter(method);
                return method.Parameters.Length > 0 && IsFormatProviderType(method.Parameters[0].Type);
            }

            return string.Equals(method.Name, "Concat", StringComparison.Ordinal);
        }

        return string.Equals(GetFullTypeName(method.ContainingType), "System.FormattableString", StringComparison.Ordinal)
            && (string.Equals(method.Name, "Invariant", StringComparison.Ordinal)
                || string.Equals(method.Name, "CurrentCulture", StringComparison.Ordinal));
    }

    private static bool IsCharSpanParameter(IMethodSymbol method)
        => method.Parameters.Length > 1
            && method.Parameters[1].Type is INamedTypeSymbol spanType
            && string.Equals(spanType.Name, "Span", StringComparison.Ordinal)
            && spanType.TypeArguments.Length == 1
            && spanType.TypeArguments[0].SpecialType == SpecialType.System_Char
            && spanType.ContainingNamespace is { } ns
            && string.Equals(ns.ToDisplayString(FullTypeNameFormat), "System", StringComparison.Ordinal);

    private static bool IsFormatProvider(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
        => IsFormatProviderType(context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type);

    private static bool IsFormatProviderType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (string.Equals(GetFullTypeName(type), "System.IFormatProvider", StringComparison.Ordinal))
        {
            return true;
        }

        return type.AllInterfaces.Any(
            iface => string.Equals(GetFullTypeName(iface), "System.IFormatProvider", StringComparison.Ordinal));
    }

    private static void InspectIdentifierSql(
        IdentifierNameSyntax identifier,
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<Location, byte> reportedLocations,
        bool flagNonConstantOperand,
        HashSet<ILocalSymbol> visitedLocals)
    {
        if (context.SemanticModel.GetConstantValue(identifier, context.CancellationToken).HasValue)
        {
            return;
        }

        var symbol = context.SemanticModel.GetSymbolInfo(identifier, context.CancellationToken).Symbol;
        if (IsSafeSymbolHole(symbol))
        {
            return;
        }

        if (symbol is ILocalSymbol local)
        {
            if (!visitedLocals.Add(local))
            {
                return;
            }

            if (InspectLocalFlow(local, identifier, context, reportedLocations, flagNonConstantOperand, visitedLocals))
            {
                return;
            }
        }

        if (flagNonConstantOperand)
        {
            ReportUnsafe(identifier, context, reportedLocations);
        }
    }

    private static bool InspectLocalFlow(
        ILocalSymbol local,
        IdentifierNameSyntax usage,
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<Location, byte> reportedLocations,
        bool flagNonConstantOperand,
        HashSet<ILocalSymbol> visitedLocals)
    {
        var traced = false;

        foreach (var syntaxRef in local.DeclaringSyntaxReferences)
        {
            if (syntaxRef.SyntaxTree != usage.SyntaxTree)
            {
                continue;
            }

            if (syntaxRef.GetSyntax(context.CancellationToken) is VariableDeclaratorSyntax
                {
                    Initializer.Value: { } initializer
                })
            {
                if (IsTraceableSqlExpression(initializer))
                {
                    InspectSqlExpression(initializer, context, reportedLocations, flagNonConstantOperand, visitedLocals);
                    traced = true;
                }
                else if (IsSafeHole(initializer, context.SemanticModel, context.CancellationToken))
                {
                    traced = true;
                }
            }
        }

        var scope = FindEnclosingFunctionBody(usage);
        if (scope is not null)
        {
            foreach (var assignment in scope
                         .DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody)
                         .OfType<AssignmentExpressionSyntax>())
            {
                if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && !assignment.IsKind(SyntaxKind.AddAssignmentExpression))
                {
                    continue;
                }

                var target = context.SemanticModel.GetSymbolInfo(assignment.Left, context.CancellationToken).Symbol;
                if (!SymbolEqualityComparer.Default.Equals(target, local))
                {
                    continue;
                }

                traced = true;
                InspectSqlExpression(
                    assignment.Right,
                    context,
                    reportedLocations,
                    flagNonConstantOperand: assignment.IsKind(SyntaxKind.AddAssignmentExpression) || flagNonConstantOperand,
                    visitedLocals);
            }
        }

        return traced;
    }

    private static bool IsTraceableSqlExpression(ExpressionSyntax expression)
    {
        expression = UnwrapParentheses(expression);
        return expression is InterpolatedStringExpressionSyntax
            or ConditionalExpressionSyntax
            or SwitchExpressionSyntax
            or BinaryExpressionSyntax
            or InvocationExpressionSyntax
            or IdentifierNameSyntax;
    }

    private static SyntaxNode? FindEnclosingFunctionBody(SyntaxNode node)
    {
        var current = node.Parent;
        while (current is not null)
        {
            switch (current)
            {
                case AnonymousFunctionExpressionSyntax anonymous:
                    return anonymous.Body;
                case BaseMethodDeclarationSyntax method:
                    return (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression;
                case LocalFunctionStatementSyntax localFn:
                    return (SyntaxNode?)localFn.Body ?? localFn.ExpressionBody?.Expression;
                case AccessorDeclarationSyntax accessor:
                    return (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression;
                case CompilationUnitSyntax:
                    return null;
            }

            current = current.Parent;
        }

        return null;
    }

    private static void InspectInterpolatedSql(
        InterpolatedStringExpressionSyntax interpolated,
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<Location, byte> reportedLocations)
    {
        foreach (var content in interpolated.Contents)
        {
            if (content is not InterpolationSyntax interpolation
                || IsSafeHole(interpolation.Expression, context.SemanticModel, context.CancellationToken))
            {
                continue;
            }

            ReportUnsafe(interpolation.Expression, context, reportedLocations);
        }
    }

    private static void ReportUnsafe(
        ExpressionSyntax expression,
        SyntaxNodeAnalysisContext context,
        ConcurrentDictionary<Location, byte> reportedLocations)
    {
        var location = expression.GetLocation();
        if (reportedLocations.TryAdd(location, 0))
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, location, expression.ToString()));
        }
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
            return field.IsConst;
        }

        if (symbol is ILocalSymbol local)
        {
            return local.IsConst;
        }

        if (symbol is IPropertySymbol property)
        {
            return SafeSqlBuilderTypes.Contains(GetFullTypeName(property.ContainingType));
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

        var fullTypeName = GetFullTypeName(method.ContainingType);
        if (SafeSqlBuilderTypes.Contains(fullTypeName))
        {
            return true;
        }

        if (SafeHoleHelpers.TryGetValue(fullTypeName, out var allowedMethods)
            && allowedMethods.Contains(method.Name))
        {
            return true;
        }

        return string.Equals(method.Name, "Table", StringComparison.Ordinal)
            && SafeTableReceiverTypes.Contains(fullTypeName)
            && AllArgumentsAreConstant(invocation, semanticModel, cancellationToken);
    }

    private static string GetFullTypeName(ITypeSymbol? type)
        => type is null ? string.Empty : type.ToDisplayString(FullTypeNameFormat);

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
