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
            "Assigning an interpolated string directly to the CommandText of a DbCommand or DbBatchCommand, or passing one " +
            "to their constructors or to DbDataSource.CreateCommand, risks SQL injection, unquoted-identifier bugs, or unparameterized LIMIT/OFFSET clauses. " +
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
            compilationContext.RegisterSyntaxNodeAction(
                nodeContext => AnalyzeDataSourceCreateCommand(nodeContext, reportedLocations),
                SyntaxKind.InvocationExpression);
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

        var state = new SqlInspectionState(context, reportedLocations);
        var initialPolicy = assignment.IsKind(SyntaxKind.AddAssignmentExpression)
            ? OperandPolicy.FlagNonConstant
            : OperandPolicy.InterpolatedOnly;
        InspectSqlExpression(assignment.Right, state, initialPolicy);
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

        if (!CarriesCommandText(ctor.ContainingType))
        {
            return;
        }

        InspectCommandTextArgument(creation.ArgumentList, ctor, new SqlInspectionState(context, reportedLocations));
    }

    private static void AnalyzeDataSourceCreateCommand(SyntaxNodeAnalysisContext context, ConcurrentDictionary<Location, byte> reportedLocations)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (invocation.ArgumentList.Arguments.Count == 0
            || context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method
            || !string.Equals(method.Name, "CreateCommand", StringComparison.Ordinal)
            || !InheritsFromAny(method.ContainingType, "System.Data.Common.DbDataSource"))
        {
            return;
        }

        InspectCommandTextArgument(invocation.ArgumentList, method, new SqlInspectionState(context, reportedLocations));
    }

    private static void InspectCommandTextArgument(ArgumentListSyntax argumentList, IMethodSymbol method, SqlInspectionState state)
    {
        var commandTextArgument = FindCommandTextArgument(argumentList, method);
        if (commandTextArgument is null)
        {
            return;
        }

        InspectSqlExpression(commandTextArgument, state, OperandPolicy.InterpolatedOnly);
    }

    private static ExpressionSyntax? FindCommandTextArgument(ArgumentListSyntax argumentList, IMethodSymbol method)
    {
        for (var i = 0; i < argumentList.Arguments.Count; i++)
        {
            var argument = argumentList.Arguments[i];
            IParameterSymbol? parameter = null;
            if (argument.NameColon is not null)
            {
                var name = argument.NameColon.Name.Identifier.Text;
                parameter = method.Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
            }
            else if (i < method.Parameters.Length)
            {
                parameter = method.Parameters[i];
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

    // Ordered from the most lenient to the strictest.
    private enum OperandPolicy
    {
        InterpolatedOnly,
        FlagNonConstant,
    }

    private enum FormattingInvocationKind
    {
        None,
        Concat,
        Format,
        FormatWithInitialBuffer,
    }

    private sealed class SqlInspectionState
    {
        public SqlInspectionState(
            SyntaxNodeAnalysisContext context,
            ConcurrentDictionary<Location, byte> reportedLocations)
        {
            Context = context;
            ReportedLocations = reportedLocations;
            VisitedLocals = new Dictionary<ILocalSymbol, OperandPolicy>(SymbolEqualityComparer.Default);
        }

        public SyntaxNodeAnalysisContext Context { get; }
        public ConcurrentDictionary<Location, byte> ReportedLocations { get; }
        private Dictionary<ILocalSymbol, OperandPolicy> VisitedLocals { get; }

        // A local met again under a stricter policy is inspected again.
        public bool TryVisit(ILocalSymbol local, OperandPolicy policy)
        {
            if (VisitedLocals.TryGetValue(local, out var visited) && visited >= policy)
            {
                return false;
            }

            VisitedLocals[local] = policy;
            return true;
        }
    }

    private static void InspectSqlExpression(
        ExpressionSyntax expression,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        expression = UnwrapParentheses(expression);
        switch (expression)
        {
            case InterpolatedStringExpressionSyntax interpolated:
                InspectInterpolatedSql(interpolated, state.Context, state.ReportedLocations);
                break;
            case ConditionalExpressionSyntax conditional:
                InspectSqlExpression(conditional.WhenTrue, state, policy);
                InspectSqlExpression(conditional.WhenFalse, state, policy);
                break;
            case SwitchExpressionSyntax switchExpression:
                InspectSwitchSql(switchExpression, state, policy);
                break;
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                InspectSqlExpression(binary.Left, state, OperandPolicy.FlagNonConstant);
                InspectSqlExpression(binary.Right, state, OperandPolicy.FlagNonConstant);
                break;
            case InvocationExpressionSyntax invocation:
                InspectInvocationSql(invocation, state, policy);
                break;
            case IdentifierNameSyntax identifier:
                InspectIdentifierSql(identifier, state, policy);
                break;
            default:
                FlagIfUnsafeOperand(expression, state, policy);
                break;
        }
    }

    private static void InspectSwitchSql(
        SwitchExpressionSyntax switchExpression,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        foreach (var arm in switchExpression.Arms)
        {
            InspectSqlExpression(arm.Expression, state, policy);
        }
    }

    private static void FlagIfUnsafeOperand(
        ExpressionSyntax expression,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        if (policy == OperandPolicy.FlagNonConstant
            && !IsSafeHole(expression, state.Context.SemanticModel, state.Context.CancellationToken))
        {
            ReportUnsafe(expression, state.Context, state.ReportedLocations);
        }
    }

    private static void InspectInvocationSql(
        InvocationExpressionSyntax invocation,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        if (state.Context.SemanticModel.GetSymbolInfo(invocation, state.Context.CancellationToken).Symbol is IMethodSymbol method)
        {
            var kind = ClassifyFormattingInvocation(method);
            if (kind != FormattingInvocationKind.None)
            {
                InspectFormattingArguments(invocation, kind, state);
                return;
            }
        }

        FlagIfUnsafeOperand(invocation, state, policy);
    }

    private static void InspectFormattingArguments(
        InvocationExpressionSyntax invocation,
        FormattingInvocationKind kind,
        SqlInspectionState state)
    {
        var skipFormatProvider = kind is FormattingInvocationKind.Format or FormattingInvocationKind.FormatWithInitialBuffer;
        var skipInitialBuffer = kind == FormattingInvocationKind.FormatWithInitialBuffer;
        for (var i = 0; i < invocation.ArgumentList.Arguments.Count; i++)
        {
            var arg = invocation.ArgumentList.Arguments[i];
            if (skipFormatProvider && i == 0 && IsFormatProvider(arg.Expression, state.Context))
            {
                continue;
            }

            if (skipInitialBuffer && i == 1)
            {
                continue;
            }

            InspectSqlExpression(arg.Expression, state, OperandPolicy.FlagNonConstant);
        }
    }

    private static FormattingInvocationKind ClassifyFormattingInvocation(IMethodSymbol method)
    {
        if (method.ContainingType?.SpecialType == SpecialType.System_String)
        {
            if (string.Equals(method.Name, "Format", StringComparison.Ordinal))
            {
                return FormattingInvocationKind.Format;
            }

            if (string.Equals(method.Name, "Create", StringComparison.Ordinal))
            {
                if (method.Parameters.Length == 0 || !IsFormatProviderType(method.Parameters[0].Type))
                {
                    return FormattingInvocationKind.None;
                }

                return IsCharSpanParameter(method)
                    ? FormattingInvocationKind.FormatWithInitialBuffer
                    : FormattingInvocationKind.Format;
            }

            return string.Equals(method.Name, "Concat", StringComparison.Ordinal)
                ? FormattingInvocationKind.Concat
                : FormattingInvocationKind.None;
        }

        var isFormattableFactory =
            string.Equals(GetFullTypeName(method.ContainingType), "System.FormattableString", StringComparison.Ordinal)
            && (string.Equals(method.Name, "Invariant", StringComparison.Ordinal)
                || string.Equals(method.Name, "CurrentCulture", StringComparison.Ordinal));
        return isFormattableFactory ? FormattingInvocationKind.Concat : FormattingInvocationKind.None;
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
        SqlInspectionState state,
        OperandPolicy policy)
    {
        if (state.Context.SemanticModel.GetConstantValue(identifier, state.Context.CancellationToken).HasValue)
        {
            return;
        }

        var symbol = state.Context.SemanticModel.GetSymbolInfo(identifier, state.Context.CancellationToken).Symbol;
        if (IsSafeSymbolHole(symbol))
        {
            return;
        }

        if (symbol is ILocalSymbol local)
        {
            if (!state.TryVisit(local, policy))
            {
                return;
            }

            var target = new LocalFlowTarget(local, identifier, FindEnclosingFunctionBody(identifier));
            if (InspectLocalFlow(target, state, policy))
            {
                return;
            }
        }

        FlagIfUnsafeOperand(identifier, state, policy);
    }

    private sealed class LocalFlowTarget
    {
        public LocalFlowTarget(ILocalSymbol local, IdentifierNameSyntax usage, SyntaxNode? scope)
        {
            Local = local;
            Usage = usage;
            Scope = scope;
        }

        public ILocalSymbol Local { get; }
        public IdentifierNameSyntax Usage { get; }
        public SyntaxNode? Scope { get; }
    }

    private static bool InspectLocalFlow(
        LocalFlowTarget target,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        var traced = InspectLocalInitializers(target, state, policy);
        if (target.Scope is not null && InspectLocalAssignments(target, state, policy))
        {
            traced = true;
        }

        return traced;
    }

    private static bool InspectLocalInitializers(
        LocalFlowTarget target,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        var traced = false;
        foreach (var syntaxRef in target.Local.DeclaringSyntaxReferences)
        {
            if (syntaxRef.SyntaxTree != target.Usage.SyntaxTree)
            {
                continue;
            }

            if (syntaxRef.GetSyntax(state.Context.CancellationToken) is not VariableDeclaratorSyntax
                {
                    Initializer.Value: { } initializer
                })
            {
                continue;
            }

            if (IsTraceableSqlExpression(initializer))
            {
                InspectSqlExpression(initializer, state, policy);
                traced = true;
            }
            else if (IsSafeHole(initializer, state.Context.SemanticModel, state.Context.CancellationToken))
            {
                traced = true;
            }
        }

        return traced;
    }

    private static bool InspectLocalAssignments(
        LocalFlowTarget target,
        SqlInspectionState state,
        OperandPolicy policy)
    {
        var traced = false;
        foreach (var assignment in target.Scope!
                     .DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody)
                     .OfType<AssignmentExpressionSyntax>())
        {
            if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && !assignment.IsKind(SyntaxKind.AddAssignmentExpression))
            {
                continue;
            }

            var assigned = state.Context.SemanticModel.GetSymbolInfo(assignment.Left, state.Context.CancellationToken).Symbol;
            if (!SymbolEqualityComparer.Default.Equals(assigned, target.Local))
            {
                continue;
            }

            traced = true;
            var assignmentPolicy = assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                ? OperandPolicy.FlagNonConstant
                : policy;
            InspectSqlExpression(assignment.Right, state, assignmentPolicy);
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

        return CarriesCommandText(property.ContainingType);
    }

    private static bool CarriesCommandText(ITypeSymbol? type)
        => InheritsFromAny(type, "System.Data.Common.DbCommand", "System.Data.Common.DbBatchCommand", "System.Data.IDbCommand")
            || type?.AllInterfaces.Any(static iface =>
                string.Equals(iface.ToDisplayString(), "System.Data.IDbCommand", StringComparison.Ordinal)) == true;

    private static bool InheritsFromAny(ITypeSymbol? type, params string[] fullTypeNames)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (fullTypeNames.Contains(current.ToDisplayString(), StringComparer.Ordinal))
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
