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
public sealed class InitOnlyCollectionDefaultAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0003";

    private static readonly ImmutableHashSet<string> ReferenceCollectionTypeMetadataNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Collections.Generic.List`1",
            "System.Collections.Generic.IList`1",
            "System.Collections.Generic.IReadOnlyList`1",
            "System.Collections.Generic.ICollection`1",
            "System.Collections.Generic.IReadOnlyCollection`1",
            "System.Collections.Generic.HashSet`1",
            "System.Collections.Generic.ISet`1",
            "System.Collections.Generic.IReadOnlySet`1",
            "System.Collections.Generic.Dictionary`2",
            "System.Collections.Generic.IDictionary`2",
            "System.Collections.Generic.IReadOnlyDictionary`2",
            "System.Collections.ObjectModel.Collection`1",
            "System.Collections.Immutable.ImmutableList`1",
            "System.Collections.Immutable.ImmutableHashSet`1",
            "System.Collections.Immutable.ImmutableDictionary`2");

    private static readonly ImmutableHashSet<string> ImmutableCollectionTypeMetadataNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Collections.Immutable.ImmutableList`1",
            "System.Collections.Immutable.ImmutableHashSet`1",
            "System.Collections.Immutable.ImmutableDictionary`2");

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Init-only collection property with default initializer does not coalesce null",
        messageFormat: "Property '{0}' uses an auto-implemented init accessor with a default empty collection initializer. Use 'init => field = value ?? [];' (or an explicit backing field) so System.Text.Json cannot overwrite it with null.",
        category: "Honua.DataIntegrity",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description:
            "Source-generated System.Text.Json can assign default (null) to omitted or null-valued init-only " +
            "collection properties, overwriting empty-collection initializers such as '= []' or '= new()'. " +
            "Coalescing null in the init accessor preserves the non-null empty collection invariant.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeProperty, SyntaxKind.PropertyDeclaration);
    }

    private static void AnalyzeProperty(SyntaxNodeAnalysisContext context)
    {
        var declaration = (PropertyDeclarationSyntax)context.Node;
        if (!HasAutoInitWithEmptyCollectionInitializer(declaration, context))
        {
            return;
        }

        var property = context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken);
        if (!IsFlaggedCollectionProperty(property))
        {
            return;
        }

        context.ReportDiagnostic(
            Diagnostic.Create(Rule, declaration.Identifier.GetLocation(), property!.Name));
    }

    private static bool HasAutoInitWithEmptyCollectionInitializer(
        PropertyDeclarationSyntax declaration,
        SyntaxNodeAnalysisContext context)
    {
        if (declaration.Initializer is null || declaration.AccessorList is null)
        {
            return false;
        }

        // Must be an auto-implemented init accessor with no body or expression body.
        var initAccessor = declaration.AccessorList.Accessors
            .FirstOrDefault(accessor => accessor.IsKind(SyntaxKind.InitAccessorDeclaration));
        if (initAccessor is null || initAccessor.Body is not null || initAccessor.ExpressionBody is not null)
        {
            return false;
        }

        return IsEmptyCollectionInitializer(declaration.Initializer.Value, context);
    }

    private static bool IsFlaggedCollectionProperty(IPropertySymbol? property)
    {
        if (property is null
            || property.IsStatic
            || property.IsAbstract
            || property.IsOverride
            || property.DeclaredAccessibility != Accessibility.Public
            || property.NullableAnnotation == NullableAnnotation.Annotated)
        {
            return false;
        }

        return IsNonNullableReferenceCollection(property.Type) && !HasAlwaysJsonIgnore(property);
    }

    private static bool IsEmptyCollectionInitializer(
        ExpressionSyntax initializer,
        SyntaxNodeAnalysisContext context)
        => initializer switch
        {
            CollectionExpressionSyntax collection => collection.Elements.Count == 0,
            ImplicitObjectCreationExpressionSyntax => true,
            ObjectCreationExpressionSyntax => true,
            InvocationExpressionSyntax invocation when invocation.Expression is MemberAccessExpressionSyntax memberAccess
                => string.Equals(memberAccess.Name.Identifier.Text, "Empty", StringComparison.Ordinal),
            MemberAccessExpressionSyntax memberAccess => IsImmutableEmptyMember(memberAccess, context),
            _ => false,
        };

    private static bool IsImmutableEmptyMember(
        MemberAccessExpressionSyntax memberAccess,
        SyntaxNodeAnalysisContext context)
    {
        if (!string.Equals(memberAccess.Name.Identifier.Text, "Empty", StringComparison.Ordinal))
        {
            return false;
        }

        var symbol = context.SemanticModel.GetSymbolInfo(memberAccess, context.CancellationToken).Symbol;
        if (symbol is not (IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true })
            || symbol.ContainingType is not INamedTypeSymbol containingType)
        {
            return false;
        }

        return ImmutableCollectionTypeMetadataNames.Contains(GetGenericMetadataName(containingType));
    }

    private static bool IsNonNullableReferenceCollection(ITypeSymbol type)
    {
        if (type.IsValueType)
        {
            return false;
        }

        if (type is IArrayTypeSymbol)
        {
            return true;
        }

        if (type is not INamedTypeSymbol namedType || !namedType.IsGenericType)
        {
            return false;
        }

        return ReferenceCollectionTypeMetadataNames.Contains(GetGenericMetadataName(namedType));
    }

    private static string GetGenericMetadataName(INamedTypeSymbol namedType)
    {
        var metadataName = namedType.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        // Strip leading "global::" and generic argument list for exact metadata lookup.
        const string globalPrefix = "global::";
        if (metadataName.StartsWith(globalPrefix, StringComparison.Ordinal))
        {
            metadataName = metadataName.Substring(globalPrefix.Length);
        }

        var angleIndex = metadataName.IndexOf('<');
        return angleIndex >= 0
            ? metadataName.Substring(0, angleIndex) + "`" + namedType.Arity
            : metadataName;
    }

    private static bool HasAlwaysJsonIgnore(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            var attrName = attribute.AttributeClass?.ToDisplayString();
            if (!string.Equals(attrName, "System.Text.Json.Serialization.JsonIgnoreAttribute", StringComparison.Ordinal))
            {
                continue;
            }

            // [JsonIgnore] with no Condition argument defaults to JsonIgnoreCondition.Always (1).
            var conditionArg = attribute.NamedArguments
                .FirstOrDefault(arg => string.Equals(arg.Key, "Condition", StringComparison.Ordinal));
            if (conditionArg.Key is null)
            {
                return true;
            }

            if (conditionArg.Value.Value is int intVal && intVal == 1)
            {
                return true;
            }
        }

        return false;
    }
}
