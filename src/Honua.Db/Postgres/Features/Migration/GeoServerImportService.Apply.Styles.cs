// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private async Task<MigrationApplyExecutionStepResult> ApplyStyleCatalogStepAsync(
        MigrationApplyPlanStep step,
        Dictionary<string, GeoServerStyleInfo> stylesById,
        IReadOnlyDictionary<string, int> publishedLayerIdsBySourceId,
        FilteredResources filteredResources,
        MigrationApplyPlanArtifact applyPlan,
        GeoServerImportRequest request,
        CancellationToken cancellationToken)
    {
        if (!stylesById.TryGetValue(step.SourceId, out var style))
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "The source style was not present in the filtered GeoServer discovery result.");
        }

        if (!request.ApplyMode || _catalogWriter == null)
        {
            return CreateExecutionStepResult(
                step,
                "manual-review",
                "Style catalog persistence is deferred until applyMode=true and a catalog writer is configured.");
        }

        var sourceFormat = string.IsNullOrWhiteSpace(style.Format) ? "sld" : style.Format.ToLowerInvariant();
        string? convertedBody = null;
        string? convertedFormat = null;
        var diagnostics = new List<StyleDiagnostic>();
        // The manifest translator marks every SLD style as
        // "unsupported" because at inventory time we cannot know whether an
        // ISldStyleConverter is registered. The apply path runs the registered
        // converter and records diagnostics, so the apply disposition must
        // reflect the converter's actual outcome rather than mirroring the
        // conservative manifest-level tag. We start optimistic ("applied")
        // and degrade to "manual-review" below when the converter is absent,
        // the SLD body is empty, conversion errors out, or the source format
        // has no deterministic converter (CSS, YSLD, etc.). Explicit
        // reviewer-driven manual-review hold-backs from the plan are still
        // respected so they are not silently promoted to applied.
        var disposition = string.Equals(step.Disposition, "manual-review", StringComparison.Ordinal)
            ? "manual-review"
            : "applied";

        if (string.Equals(sourceFormat, "sld", StringComparison.Ordinal))
        {
            // Reuse the existing ISldStyleConverter; do NOT reimplement converter
            // logic in the apply path. When the converter is not registered, the
            // style is still persisted but tagged manual-review with a converter
            // diagnostic so the evidence pack carries an explicit record.
            if (_sldConverter == null)
            {
                diagnostics.Add(new StyleDiagnostic(
                    "error",
                    "No ISldStyleConverter is registered; SLD style was persisted without conversion. Apply via the per-layer admin SLD endpoint to attach a MapLibre style."));
                disposition = "manual-review";
            }
            else if (string.IsNullOrWhiteSpace(style.SldContent))
            {
                diagnostics.Add(new StyleDiagnostic(
                    "error",
                    "SLD style has no embedded body; conversion was skipped."));
                disposition = "manual-review";
            }
            else
            {
                var conversion = _sldConverter.Convert(style.SldContent!);
                foreach (var warning in conversion.Warnings)
                {
                    diagnostics.Add(new StyleDiagnostic("warning", warning));
                }
                foreach (var error in conversion.Errors)
                {
                    diagnostics.Add(new StyleDiagnostic("error", error));
                }

                if (conversion.MapLibreLayersJson is { Length: > 0 } mapLibreJson)
                {
                    convertedBody = mapLibreJson;
                    convertedFormat = "maplibre-layers-json";
                }

                // Conversion produced no layers (HasErrors), or converter
                // emitted at least one error diagnostic: do not claim visual
                // parity; mark the row manual-review.
                if (conversion.HasErrors)
                {
                    disposition = "manual-review";
                }
            }
        }
        else if (!string.Equals(sourceFormat, "mbstyle", StringComparison.Ordinal))
        {
            // Non-SLD/non-GL-style formats (CSS, YSLD, etc.) are persisted as
            // manual-review because Honua does not have a deterministic
            // converter for them.
            diagnostics.Add(new StyleDiagnostic(
                "error",
                $"Source style format '{sourceFormat}' is not supported by Honua's deterministic style converter; persisted as manual-review."));
            disposition = "manual-review";
        }

        var targetStyleId = BuildTargetStyleId(applyPlan.Source, style);

        try
        {
            var styleRequest = new MigrationStyleRequest
            {
                SourceKind = applyPlan.SourceKind,
                SourceId = step.SourceId,
                TargetStyleId = targetStyleId,
                StyleName = style.Name,
                WorkspaceName = string.IsNullOrWhiteSpace(style.WorkspaceName) ? null : style.WorkspaceName,
                SourceFormat = sourceFormat,
                SourceLanguageVersion = string.IsNullOrWhiteSpace(style.LanguageVersion) ? null : style.LanguageVersion,
                SourceBody = string.IsNullOrWhiteSpace(style.SldContent) ? null : style.SldContent,
                ConvertedBody = convertedBody,
                ConvertedFormat = convertedFormat,
                DiagnosticsJson = SerializeStyleDiagnostics(diagnostics),
                // Stage evidence conservatively. This row is promoted to applied only
                // after the render-facing catalogs accept every assignment.
                ReviewDisposition = "manual-review"
            };
            var outcome = await _catalogWriter.EnsureStyleAsync(
                    _connectionProvider.GetConnectionString(),
                    styleRequest,
                    cancellationToken)
                .ConfigureAwait(false);

            var diagnosticSummary = BuildStyleDiagnosticSummary(diagnostics);
            if (disposition == "manual-review")
            {
                return CreateExecutionStepResult(
                    step,
                    "manual-review",
                    $"Persisted style '{step.SourceId}' with manual-review disposition. {diagnosticSummary} Do not claim visual parity until the diagnostics are resolved.");
            }

            if (_styleApplicator == null)
            {
                return CreateExecutionStepResult(
                    step,
                    "manual-review",
                    $"Persisted converted style '{step.SourceId}' as migration evidence, but the live style applicator is unavailable; no render-facing assignment was made.");
            }

            var layerTargets = BuildStyleLayerTargets(
                step.SourceId,
                filteredResources,
                publishedLayerIdsBySourceId);
            var liveOutcome = await _styleApplicator.ApplyAsync(
                    new MigrationLiveStyleApplyRequest
                    {
                        TargetStyleId = targetStyleId,
                        Title = style.Name,
                        MapLibreLayersJson = convertedBody,
                        ReviewDisposition = disposition,
                        LayerTargets = layerTargets
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (liveOutcome is MigrationStyleApplyOutcome.Applied or MigrationStyleApplyOutcome.AlreadyApplied)
            {
                _ = await _catalogWriter.EnsureStyleAsync(
                        _connectionProvider.GetConnectionString(),
                        styleRequest with { ReviewDisposition = "applied" },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return liveOutcome switch
            {
                MigrationStyleApplyOutcome.Applied => CreateExecutionStepResult(
                    step,
                    "applied",
                    $"Applied {sourceFormat} style '{step.SourceId}' to migration evidence and {layerTargets.Count} published render-facing layer(s).{(diagnosticSummary.Length > 0 ? " " + diagnosticSummary : string.Empty)}"),
                MigrationStyleApplyOutcome.AlreadyApplied => CreateExecutionStepResult(
                    step,
                    "already-applied",
                    $"Style '{step.SourceId}' and its {layerTargets.Count} live layer assignment(s) already match; idempotent re-apply made no changes."),
                MigrationStyleApplyOutcome.SkippedNoPublishedLayers => CreateExecutionStepResult(
                    step,
                    "manual-review",
                    $"Persisted converted style '{step.SourceId}' as migration evidence, but no successfully published target layer referenced it; no render-facing assignment was made."),
                MigrationStyleApplyOutcome.SkippedConflict => CreateExecutionStepResult(
                    step,
                    "manual-review",
                    $"Persisted style '{step.SourceId}' as migration evidence, but operator-owned live style content or stale associations conflict with replay; no live content was overwritten."),
                _ => CreateExecutionStepResult(
                    step,
                    outcome == MigrationCatalogWriteOutcome.AlreadyExists ? "already-applied" : "manual-review",
                    $"Style '{step.SourceId}' was not applied to live storage because its conversion requires review.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ApplyStepFailed(_logger, "style", step.SourceId, ex);
            return CreateExecutionStepResult(
                step,
                "failed",
                $"Style apply for '{step.SourceId}' failed unexpectedly and requires operator review.");
        }
    }

    private static List<MigrationStyleLayerTarget> BuildStyleLayerTargets(
        string sourceStyleId,
        FilteredResources filteredResources,
        IReadOnlyDictionary<string, int> publishedLayerIdsBySourceId)
    {
        var styleIdsByReference = BuildStyleReferenceLookup(filteredResources.Styles);
        var targets = new List<MigrationStyleLayerTarget>();
        foreach (var layer in filteredResources.Layers.OrderBy(GetLayerId, StringComparer.Ordinal))
        {
            if (!publishedLayerIdsBySourceId.TryGetValue(GetLayerId(layer), out var targetLayerId))
            {
                continue;
            }

            if (ResolveStyleIds(styleIdsByReference, layer.WorkspaceName, layer.DefaultStyle)
                .Contains(sourceStyleId, StringComparer.Ordinal))
            {
                targets.Add(new MigrationStyleLayerTarget(targetLayerId, 0));
                continue;
            }

            for (var index = 0; index < layer.AlternativeStyles.Length; index++)
            {
                if (ResolveStyleIds(styleIdsByReference, layer.WorkspaceName, layer.AlternativeStyles[index])
                    .Contains(sourceStyleId, StringComparer.Ordinal))
                {
                    targets.Add(new MigrationStyleLayerTarget(targetLayerId, index + 1));
                    break;
                }
            }
        }

        return targets;
    }

    private static string BuildTargetStyleId(MigrationSourceIdentity source, GeoServerStyleInfo style)
    {
        var workspace = string.IsNullOrWhiteSpace(style.WorkspaceName) ? "global" : style.WorkspaceName;
        var service = NormalizeCatalogServiceName(source.DisplayName ?? source.BaseUrl ?? "geoserver-import");
        var styleName = NormalizeCatalogServiceName($"{workspace}-{style.Name}");
        return $"style:{service}:{styleName}";
    }

    private static string SerializeStyleDiagnostics(IReadOnlyList<StyleDiagnostic> diagnostics)
    {
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var diagnostic in diagnostics)
            {
                writer.WriteStartObject();
                writer.WriteString("severity", diagnostic.Severity);
                writer.WriteString("message", diagnostic.Message);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildStyleDiagnosticSummary(IReadOnlyList<StyleDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
        {
            return string.Empty;
        }

        var warningCount = diagnostics.Count(static d => string.Equals(d.Severity, "warning", StringComparison.Ordinal));
        var errorCount = diagnostics.Count(static d => string.Equals(d.Severity, "error", StringComparison.Ordinal));
        return $"Recorded {errorCount} error and {warningCount} warning conversion diagnostic(s).";
    }

    private readonly record struct StyleDiagnostic(string Severity, string Message);
}
