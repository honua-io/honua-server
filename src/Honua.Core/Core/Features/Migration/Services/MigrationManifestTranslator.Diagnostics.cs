// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public static partial class MigrationManifestTranslator
{
    // <=10 categories on a uniqueValue or classBreaks renderer keep the renderer eligible for the
    // assisted lane. Above this threshold target apply cannot reasonably re-bind a default style and
    // the renderer is escalated to manual review per the slice 4 contract.
    private const int RendererAssistedCategoryLimit = 10;

    private static readonly HashSet<string> SupportedRendererKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "simple",
        "uniqueValue",
        "classBreaks"
    };

    private static readonly HashSet<string> ManualReviewRendererKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "dictionary",
        "rasterShaded",
        "rasterColormap",
        "vectorField",
        "temporal",
        "heatmap",
        "stretched",
        "classedColor",
        "classedSize"
    };

    private enum SimpleRendererComplication
    {
        None,
        ExternalSymbol,
        ComplexExpression
    }

    private sealed class RendererClassificationInput
    {
        public required string RendererKind { get; init; }

        public int? CategoryCount { get; init; }

        public SimpleRendererComplication Complication { get; init; }
    }

    private static MigrationManifestRendererDiagnostic[] BuildResourceRendererDiagnostics(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource,
        string targetServiceName,
        string targetResourceName)
    {
        if (!MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind))
        {
            return [];
        }

        var diagnostics = new List<MigrationManifestRendererDiagnostic>();

        foreach (var style in inventory.Styles
                     .Where(style => string.Equals(style.Kind, "renderer", StringComparison.OrdinalIgnoreCase))
                     .Where(style => style.ResourceIds.Contains(resource.Id, StringComparer.Ordinal))
                     .OrderBy(static style => style.Id, StringComparer.Ordinal))
        {
            var rendererKind = style.Metadata.TryGetValue("rendererType", out var advertisedKind) &&
                               !string.IsNullOrWhiteSpace(advertisedKind)
                ? advertisedKind
                : "unknown";
            var categoryCount = ExtractRendererCategoryCount(style.Metadata, rendererKind);
            var complication = style.ExternalDependencyIds.Length > 0
                ? SimpleRendererComplication.ExternalSymbol
                : HasComplexExpression(style.Metadata)
                    ? SimpleRendererComplication.ComplexExpression
                    : SimpleRendererComplication.None;
            var input = new RendererClassificationInput
            {
                RendererKind = rendererKind,
                CategoryCount = categoryCount,
                Complication = complication
            };

            var (classification, reason, suggestedTargetStyleId) = ClassifyRenderer(
                input,
                targetServiceName,
                targetResourceName);

            diagnostics.Add(new MigrationManifestRendererDiagnostic
            {
                SourceStyleId = style.Id,
                SourceResourceId = resource.Id,
                RendererKind = rendererKind,
                CategoryCount = categoryCount,
                Classification = classification,
                SuggestedTargetStyleId = suggestedTargetStyleId,
                Reason = reason
            });
        }

        return diagnostics
            .OrderBy(static d => d.SourceStyleId, StringComparer.Ordinal)
            .ToArray();
    }

    private static int? ExtractRendererCategoryCount(Dictionary<string, string> metadata, string rendererKind)
    {
        // The scanner surfaces the number of uniqueValue infos / classBreaks infos via metadata so
        // the translator can decide assisted vs manual-review without re-parsing the renderer JSON.
        var key = rendererKind.Equals("classBreaks", StringComparison.OrdinalIgnoreCase)
            ? "classBreakInfoCount"
            : rendererKind.Equals("uniqueValue", StringComparison.OrdinalIgnoreCase)
                ? "uniqueValueInfoCount"
                : null;

        if (key is null)
        {
            return null;
        }

        if (metadata.TryGetValue(key, out var raw) &&
            int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0)
        {
            return parsed;
        }

        return null;
    }

    private static bool HasComplexExpression(Dictionary<string, string> metadata)
        => metadata.TryGetValue("hasComplexExpression", out var raw) &&
           bool.TryParse(raw, out var parsed) && parsed;

    private static MigrationManifestLabelClassDiagnostic[] BuildResourceLabelClassDiagnostics(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        if (!MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind))
        {
            return [];
        }

        var diagnostics = new List<MigrationManifestLabelClassDiagnostic>();

        foreach (var style in inventory.Styles
                     .Where(style => string.Equals(style.Kind, "renderer", StringComparison.OrdinalIgnoreCase))
                     .Where(style => style.ResourceIds.Contains(resource.Id, StringComparer.Ordinal))
                     .OrderBy(static style => style.Id, StringComparer.Ordinal))
        {
            // The scanner surfaces per-label-class entries via metadata keys of the form
            // "labelClass.{index}.expression" and "labelClass.{index}.expressionEngine"; the
            // translator iterates by index until the expression key disappears.
            for (var index = 0; ; index++)
            {
                var expressionKey = $"labelClass.{index}.expression";
                var hasExpression = style.Metadata.TryGetValue(expressionKey, out var expression);
                var engineKey = $"labelClass.{index}.expressionEngine";
                var hasEngine = style.Metadata.TryGetValue(engineKey, out var engine);

                if (!hasExpression && !hasEngine)
                {
                    break;
                }

                var trimmedExpression = string.IsNullOrWhiteSpace(expression) ? null : expression;
                var trimmedEngine = string.IsNullOrWhiteSpace(engine) ? null : engine;

                var (classification, reason) = ClassifyLabelClass(trimmedExpression, trimmedEngine);

                diagnostics.Add(new MigrationManifestLabelClassDiagnostic
                {
                    SourceStyleId = style.Id,
                    SourceResourceId = resource.Id,
                    LabelClassIndex = index,
                    Expression = trimmedExpression,
                    ExpressionEngine = trimmedEngine,
                    Classification = classification,
                    Reason = reason
                });
            }
        }

        return diagnostics
            .OrderBy(static d => d.SourceStyleId, StringComparer.Ordinal)
            .ThenBy(static d => d.LabelClassIndex)
            .ToArray();
    }

    private static bool IsSimpleFieldToken(string expression)
    {
        // Recognize "[FIELD]" or "{FIELD}" with no surrounding literal text.
        if (expression.Length < 3)
        {
            return false;
        }

        var first = expression[0];
        var last = expression[^1];
        if (!((first == '[' && last == ']') || (first == '{' && last == '}')))
        {
            return false;
        }

        var inner = expression[1..^1];
        if (string.IsNullOrWhiteSpace(inner))
        {
            return false;
        }

        // Reject expressions that contain whitespace, brackets, or operator characters in the inner.
        foreach (var ch in inner)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '.')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}
