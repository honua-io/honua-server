// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public static partial class MigrationManifestTranslator
{
    public static MigrationManifestArtifact Translate(
        MigrationSourceInventoryArtifact inventory,
        MigrationManifestTranslationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(inventory);

        var targetServiceName = options?.ImportTarget?.ServiceName ?? NormalizeName(
            options?.TargetServiceName ?? inventory.Source.DisplayName,
            fallback: "migration-service");
        var targetResources = new List<MigrationManifestTargetResource>();
        var styleActions = new List<MigrationManifestStyleAction>();
        var servicePlans = new List<MigrationManifestServicePlan>();
        var identityRemaps = new List<MigrationManifestIdentityRemap>();
        var manualReviewItems = new List<MigrationManifestReviewItem>();
        var unsupportedItems = new List<MigrationManifestReviewItem>();
        var allocatedResourceNames = new HashSet<string>(StringComparer.Ordinal);
        var allocatedStyleNames = new HashSet<string>(StringComparer.Ordinal);
        var sourceProtocol = GetSourceProtocol(inventory);

        var serviceIdentity = BuildServiceIdentity(inventory, targetServiceName, options?.ImportTarget);

        foreach (var resource in inventory.Resources.OrderBy(static item => item.Id, StringComparer.Ordinal))
        {
            AddReviewItems(
                inventory.SourceKind,
                resource.Id,
                resource.Kind,
                resource.Compatibility,
                manualReviewItems,
                unsupportedItems);

            if (IsIncompatible(resource.Compatibility.Level))
            {
                continue;
            }

            var action = IsPartial(resource.Compatibility.Level) ? "manual-review" : "publish";
            var targetResourceName = AllocateUniqueName(
                NormalizeName(resource.Name, fallback: resource.Id),
                resource.Id,
                allocatedResourceNames);
            var targetResourceId = BuildTargetId("resource", targetServiceName, targetResourceName);
            var identity = BuildResourceIdentity(
                inventory,
                resource,
                serviceIdentity,
                targetServiceName,
                targetResourceId,
                targetResourceName);
            var attachments = BuildResourceAttachments(
                inventory,
                resource,
                targetServiceName,
                targetResourceName);
            var relationships = BuildResourceRelationships(
                inventory,
                resource,
                targetServiceName,
                targetResourceName);
            var rendererDiagnostics = BuildResourceRendererDiagnostics(
                inventory,
                resource,
                targetServiceName,
                targetResourceName);
            var labelClassDiagnostics = BuildResourceLabelClassDiagnostics(
                inventory,
                resource);

            targetResources.Add(new MigrationManifestTargetResource
            {
                SourceResourceId = resource.Id,
                SourceKind = resource.Kind,
                Action = action,
                TargetResourceId = targetResourceId,
                TargetServiceName = targetServiceName,
                TargetResourceName = targetResourceName,
                GeometryType = resource.GeometryType,
                MigrationMode = GetResourceMigrationMode(inventory.SourceKind, resource),
                SourceProtocol = sourceProtocol,
                Fields = resource.Fields.OrderBy(static item => item.Name, StringComparer.Ordinal).ToArray(),
                Capabilities = Order(resource.Capabilities),
                SpatialReferences = resource.SpatialReferences
                    .OrderBy(static item => item.Role, StringComparer.Ordinal)
                    .ThenBy(static item => item.SourceValue, StringComparer.Ordinal)
                    .ToArray(),
                StyleIds = Order(resource.StyleIds),
                ExternalDependencyIds = BuildResourceExternalDependencyIds(inventory, resource),
                Identity = identity,
                Attachments = attachments,
                Relationships = relationships,
                RendererDiagnostics = rendererDiagnostics,
                LabelClassDiagnostics = labelClassDiagnostics,
                Compatibility = resource.Compatibility
            });
            identityRemaps.Add(new MigrationManifestIdentityRemap
            {
                SourceId = resource.Id,
                SourceKind = resource.Kind,
                TargetId = targetResourceId,
                TargetKind = "resource",
                TargetName = targetResourceName,
                Action = action,
                IdentityStability = identity.IdentityStability,
                Reason = identity.IdentityRemapReason
            });
        }

        foreach (var style in inventory.Styles.OrderBy(static item => item.Id, StringComparer.Ordinal))
        {
            AddReviewItems(
                inventory.SourceKind,
                style.Id,
                style.Kind,
                style.Compatibility,
                manualReviewItems,
                unsupportedItems);

            var action = IsCompatible(style.Compatibility.Level) ? "import" : "manual-review";
            var targetStyleName = AllocateUniqueName(
                NormalizeName(style.Name, fallback: style.Id),
                style.Id,
                allocatedStyleNames);
            var targetStyleId = BuildTargetId("style", targetServiceName, targetStyleName);

            styleActions.Add(new MigrationManifestStyleAction
            {
                SourceStyleId = style.Id,
                TargetStyleId = targetStyleId,
                Action = action,
                Format = style.Format,
                ResourceIds = Order(style.ResourceIds),
                ExternalDependencyIds = Order(style.ExternalDependencyIds),
                Compatibility = style.Compatibility
            });
            identityRemaps.Add(new MigrationManifestIdentityRemap
            {
                SourceId = style.Id,
                SourceKind = style.Kind,
                TargetId = targetStyleId,
                TargetKind = "style",
                TargetName = targetStyleName,
                Action = action,
                IdentityStability = string.Equals(style.Id, targetStyleId, StringComparison.Ordinal)
                    ? MigrationManifestIdentityStabilities.Preserved
                    : MigrationManifestIdentityStabilities.Remapped,
                Reason = string.Equals(style.Id, targetStyleId, StringComparison.Ordinal)
                    ? null
                    : "Honua reserves a deterministic style identifier scoped to the target service."
            });
        }

        foreach (var dependency in inventory.ExternalDependencies.OrderBy(static item => item.Id, StringComparer.Ordinal))
        {
            AddReviewItems(
                inventory.SourceKind,
                dependency.Id,
                dependency.Kind,
                dependency.Compatibility,
                manualReviewItems,
                unsupportedItems);
        }

        servicePlans.AddRange(BuildServicePlans(inventory, targetServiceName, serviceIdentity));

        var orderedIdentityRemaps = identityRemaps
            .OrderBy(static item => item.SourceId, StringComparer.Ordinal)
            .ThenBy(static item => item.TargetId, StringComparer.Ordinal)
            .ToArray();
        var identityRemapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var remap in orderedIdentityRemaps)
        {
            if (string.Equals(remap.IdentityStability, MigrationManifestIdentityStabilities.Preserved, StringComparison.Ordinal))
            {
                continue;
            }

            if (identityRemapping.TryGetValue(remap.SourceId, out var existingTarget) &&
                !string.Equals(existingTarget, remap.TargetId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Source identifier '{remap.SourceId}' is mapped to conflicting target identifiers " +
                    $"'{existingTarget}' and '{remap.TargetId}'. App migration tooling cannot apply ambiguous remappings; " +
                    "fix the source inventory so each source id resolves to a single target.");
            }

            identityRemapping[remap.SourceId] = remap.TargetId;
        }

        var fidelityMatrix = inventory.FidelityClassifications.Length > 0
            ? MigrationFidelityMatrixBuilder.Build(inventory.FidelityClassifications, orderedIdentityRemaps)
            : inventory.FidelityMatrix;

        return new MigrationManifestArtifact
        {
            SourceArtifactKind = inventory.ArtifactKind,
            SourceArtifactVersion = inventory.ArtifactVersion,
            SourceKind = inventory.SourceKind,
            Source = inventory.Source,
            Summary = new MigrationManifestSummary
            {
                SourceResourceCount = inventory.Resources.Length,
                TargetResourceCount = targetResources.Count,
                StyleActionCount = styleActions.Count,
                ServicePlanCount = servicePlans.Count,
                ManualReviewCount = manualReviewItems.Count,
                UnsupportedCount = unsupportedItems.Count
            },
            TargetResources = targetResources.ToArray(),
            StyleActions = styleActions.ToArray(),
            ServicePlans = servicePlans
                .OrderBy(static item => item.SourceContainerId, StringComparer.Ordinal)
                .ToArray(),
            IdentityRemaps = orderedIdentityRemaps,
            IdentityRemapping = identityRemapping,
            FidelityMatrix = fidelityMatrix,
            ManualReviewItems = manualReviewItems
                .OrderBy(static item => item.SourceId, StringComparer.Ordinal)
                .ThenBy(static item => item.Code, StringComparer.Ordinal)
                .ToArray(),
            UnsupportedItems = unsupportedItems
                .OrderBy(static item => item.SourceId, StringComparer.Ordinal)
                .ThenBy(static item => item.Code, StringComparer.Ordinal)
                .ToArray()
        };
    }

    private static string? NormalizeCardinality(string? cardinality)
    {
        if (string.IsNullOrWhiteSpace(cardinality))
        {
            return null;
        }

        return cardinality.Trim().ToUpperInvariant() switch
        {
            "1:1" or "ONE_TO_ONE" or "ONETOONE" or "ESRIRELCARDINALITYONETOONE" => "1:1",
            "1:N" or "1:M" or "ONE_TO_MANY" or "ONETOMANY" or "ESRIRELCARDINALITYONETOMANY" => "1:N",
            "M:N" or "MANY_TO_MANY" or "MANYTOMANY" or "ESRIRELCARDINALITYMANYTOMANY" => "M:N",
            _ => null
        };
    }

    private static (string Classification, string? Reason, string? SuggestedTargetStyleId) ClassifyRenderer(
        RendererClassificationInput input,
        string targetServiceName,
        string targetResourceName)
    {
        if (string.Equals(input.RendererKind, "simple", StringComparison.OrdinalIgnoreCase))
        {
            return ClassifySimpleRenderer(input, targetServiceName, targetResourceName);
        }

        if (string.Equals(input.RendererKind, "uniqueValue", StringComparison.OrdinalIgnoreCase))
        {
            return ClassifyCategorizedRenderer(
                input.CategoryCount,
                "uniqueValue",
                $"target:style:{targetServiceName}:{targetResourceName}:unique-value");
        }

        if (string.Equals(input.RendererKind, "classBreaks", StringComparison.OrdinalIgnoreCase))
        {
            return ClassifyCategorizedRenderer(
                input.CategoryCount,
                "classBreaks",
                $"target:style:{targetServiceName}:{targetResourceName}:class-breaks");
        }

        if (ManualReviewRendererKinds.Contains(input.RendererKind))
        {
            return (
                MigrationManifestRendererClassifications.ManualReview,
                $"Renderer '{input.RendererKind}' uses dictionary lookups, raster shading, or other Esri-specific drawing strategies that this slice does not translate automatically.",
                null);
        }

        return (
            MigrationManifestRendererClassifications.Unsupported,
            $"Renderer kind '{input.RendererKind}' is not recognized by the automated lane and cannot be migrated by this slice.",
            null);
    }

    private static (string Classification, string? Reason, string? SuggestedTargetStyleId) ClassifySimpleRenderer(
        RendererClassificationInput input,
        string targetServiceName,
        string targetResourceName)
    {
        var suggested = $"target:style:{targetServiceName}:{targetResourceName}:simple";
        return input.Complication switch
        {
            SimpleRendererComplication.ExternalSymbol => (
                MigrationManifestRendererClassifications.Assisted,
                "Simple renderer references one or more external symbol URLs; target apply must mirror or replace the external symbol assets before binding the suggested target style.",
                suggested),
            SimpleRendererComplication.ComplexExpression => (
                MigrationManifestRendererClassifications.Assisted,
                "Simple renderer uses a complex expression; target apply must translate or review the expression before binding the suggested target style.",
                suggested),
            _ => (MigrationManifestRendererClassifications.Automated, null, suggested)
        };
    }

    private static (string Classification, string? Reason, string? SuggestedTargetStyleId) ClassifyCategorizedRenderer(
        int? categoryCount,
        string rendererKind,
        string suggestedTargetStyleId)
    {
        var isUniqueValue = string.Equals(rendererKind, "uniqueValue", StringComparison.Ordinal);
        if (categoryCount is { } count && count > RendererAssistedCategoryLimit)
        {
            var (unitPlural, laneUnit, action) = isUniqueValue
                ? ("categories", "category", "review and consolidate categories")
                : ("breaks", "break", "review and simplify class breaks");
            return (
                MigrationManifestRendererClassifications.ManualReview,
                $"Renderer '{rendererKind}' advertises {count} {unitPlural}, exceeding the {RendererAssistedCategoryLimit}-{laneUnit} assisted lane; operator must {action} before migration.",
                null);
        }

        var bindingLabel = isUniqueValue ? "category" : "class-break";
        return (
            MigrationManifestRendererClassifications.Assisted,
            $"Renderer '{rendererKind}' captured; target apply recreates the {bindingLabel} bindings during the assisted style step.",
            suggestedTargetStyleId);
    }

    private static (string Classification, string? Reason) ClassifyLabelClass(string? expression, string? engine)
    {
        if (!string.IsNullOrWhiteSpace(engine) &&
            engine.Trim().Equals("VBScript", StringComparison.OrdinalIgnoreCase))
        {
            return (
                MigrationManifestLabelClassClassifications.Unsupported,
                "VBScript label expressions are not portable to Honua; operator must rewrite the expression in Arcade or simplify to a field token before migration.");
        }

        if (!string.IsNullOrWhiteSpace(engine) &&
            (engine.Trim().Equals("JScript", StringComparison.OrdinalIgnoreCase) ||
             engine.Trim().Equals("Python", StringComparison.OrdinalIgnoreCase)))
        {
            return (
                MigrationManifestLabelClassClassifications.ManualReview,
                $"Label expression engine '{engine.Trim()}' is captured for operator review; Honua does not execute Esri scripting engines.");
        }

        if (string.IsNullOrWhiteSpace(expression))
        {
            return (
                MigrationManifestLabelClassClassifications.ManualReview,
                "Label class did not advertise an expression; operator must confirm the label binding before migration.");
        }

        var trimmed = expression.Trim();
        // A pure field token like "[NAME]" or {NAME} maps cleanly to a Honua field-substitution label.
        if (IsSimpleFieldToken(trimmed))
        {
            return (MigrationManifestLabelClassClassifications.Automated, null);
        }

        // Arcade or complex expressions need operator-supervised follow-up.
        if (!string.IsNullOrWhiteSpace(engine) &&
            engine.Trim().Equals("Arcade", StringComparison.OrdinalIgnoreCase))
        {
            return (
                MigrationManifestLabelClassClassifications.Assisted,
                "Arcade label expression captured; target apply recreates the expression during the assisted label step.");
        }

        return (
            MigrationManifestLabelClassClassifications.ManualReview,
            "Label expression mixes field tokens with literal text or function calls and was captured for operator review before migration.");
    }
}
