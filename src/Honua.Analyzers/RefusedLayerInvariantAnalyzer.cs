// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RefusedLayerInvariantAnalyzer : DiagnosticAnalyzer
{
    public const string BroadCatchDiagnosticId = "HN0006a";
    public const string MissingFieldMaskDiagnosticId = "HN0006b";

    private static readonly ImmutableHashSet<string> BroadCatchAssemblies =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "Honua.Server",
            "Honua.Ai",
            "Honua.Io",
            "Honua.Protocols",
            "Honua.Import",
            "Honua.Scene");

    private static readonly ImmutableHashSet<string> FieldMaskAssemblies =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "Honua.Server",
            "Honua.Ai",
            "Honua.Io",
            "Honua.Protocols",
            "Honua.Hosting",
            "Honua.Import",
            "Honua.Scene");

    internal static readonly DiagnosticDescriptor BroadCatchRule = new(
        id: BroadCatchDiagnosticId,
        title: "Broad catch swallows ResourceAccessDeniedException at request boundary",
        messageFormat: "Broad catch in '{0}' may convert ResourceAccessDeniedException into a generic failure. Add a sibling catch (ResourceAccessDeniedException), narrow the when filter, delegate to a canonical mapper, or add '// honua-allow: HN0006a <reason>'.",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description:
            "Request-boundary catch clauses that catch System.Exception and return an error response " +
            "without preserving ResourceAccessDeniedException turn refused-layer 403 decisions into 500 " +
            "or generic failures.");

    internal static readonly DiagnosticDescriptor MissingFieldMaskRule = new(
        id: MissingFieldMaskDiagnosticId,
        title: "Resource access check missing field-mask refusal check",
        messageFormat: "'{0}' calls '{1}' without checking caller-visible field masks in the same method. Call CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync or mark an internal helper with [ChecksFieldMaskAtCaller].",
        category: "Honua.Security",
        defaultSeverity: DiagnosticSeverity.Error,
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
            context.RegisterSyntaxNodeAction(RefusedLayerBroadCatchAnalysis.AnalyzeCatchClause, SyntaxKind.CatchClause);
        }

        if (IsTargetAssembly(assemblyName, FieldMaskAssemblies))
        {
            context.RegisterSyntaxNodeAction(RefusedLayerFieldMaskAnalysis.AnalyzeAccessInvocation, SyntaxKind.InvocationExpression);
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
}
