// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Ai.Discovery;
using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Spec.Abstractions;
using Honua.Core.Features.Spec.Domain;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.ServiceDefaults;
using Honua.Ai.Grounding;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Grounding.Spec;

internal sealed partial class SpecGroundingService
{
    private static readonly string[] CrsCandidates = ["EPSG:3857", "EPSG:32604", "EPSG:26910"];
    private static readonly string[] UnitCandidates = ["km", "m", "mi", "ft", "nm"];
    private const string NoFilterValueMessage = "The filter turn does not name a value to keep.";
    private const string RoadmapPointer = "See docs/developer/spec-grammar/spec-grammar-v1.0.md for the supported S1 scope.";

    private readonly ISpecCanonicalizer _canonicalizer;
    private readonly ISpecValidator _validator;
    private readonly SpecMutationApplier _applier;
    private readonly SpecSummarizer _summarizer;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SpecGroundingService> _logger;

    public SpecGroundingService(
        ISpecCanonicalizer canonicalizer,
        ISpecValidator validator,
        SpecMutationApplier applier,
        SpecSummarizer summarizer,
        IServiceScopeFactory scopeFactory,
        ILogger<SpecGroundingService> logger)
    {
        _canonicalizer = canonicalizer;
        _validator = validator;
        _applier = applier;
        _summarizer = summarizer;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<SpecGroundingResult> MutateAsync(
        SpecDocument currentSpec,
        string turn,
        SpecGroundingContext? context,
        ClarificationResponse? clarificationAnswer,
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentSpec);
        ArgumentException.ThrowIfNullOrWhiteSpace(turn);

        var retried = clarificationAnswer is not null;
        SpecGroundingLog.MutateStarted(_logger, turn.Length, retried);

        var warnings = new List<SpecDiagnostic>();
        var layers = await LoadLayersAsync(warnings, principal, cancellationToken).ConfigureAwait(false);
        var catalogSnapshot = layers.Count == 0
            ? StaticSpecCatalogSnapshot.Empty
            : new MetadataV2SpecCatalogSnapshot(layers);

        var inputDiagnostics = _validator.Validate(currentSpec, catalogSnapshot).Diagnostics;
        warnings.AddRange(inputDiagnostics.Where(diagnostic => diagnostic.Severity != SpecDiagnosticSeverity.Error));
        if (HasError(inputDiagnostics))
        {
            var errors = inputDiagnostics.Where(diagnostic => diagnostic.Severity == SpecDiagnosticSeverity.Error).ToArray();
            SpecGroundingTelemetry.RecordValidationFailures(errors.Select(diagnostic => diagnostic.Code.ToString()));
            SpecGroundingTelemetry.RecordMutateTurn(clarified: false, retried: retried, errorKind: "unresolvable");
            SpecGroundingLog.MutateRejected(_logger, "unresolvable", "The input spec is not valid.");
            return new SpecGroundingResult
            {
                ErrorKind = SpecGroundingErrorKind.Unresolvable,
                ErrorMessage = "The input spec is not valid.",
                Warnings = warnings.Concat(errors).ToArray()
            };
        }

        var normalizedContext = context ?? new SpecGroundingContext();
        var answers = new SpecClarificationAnswers(clarificationAnswer);
        var workingDocument = currentSpec;
        var mutations = new List<SpecMutation>();
        var handledAnyClause = false;

        foreach (var clause in SplitClauses(turn))
        {
            if (IsOutOfScope(clause))
            {
                var message = $"Turn '{clause}' is outside the supported spec-grounding scope. {RoadmapPointer}";
                SpecGroundingTelemetry.RecordMutateTurn(clarified: false, retried: retried, errorKind: "out_of_scope");
                SpecGroundingLog.MutateRejected(_logger, "out_of_scope", message);
                warnings.Add(SpecDiagnostic.Warning(
                    SpecDiagnosticCode.UnknownOperator,
                    RoadmapPointer,
                    SourceSpan.Synthetic));
                return new SpecGroundingResult
                {
                    ErrorKind = SpecGroundingErrorKind.OutOfScope,
                    ErrorMessage = message,
                    Warnings = warnings
                };
            }

            var clauseResult = await PlanClauseAsync(
                workingDocument,
                clause,
                normalizedContext,
                answers,
                layers,
                principal,
                cancellationToken).ConfigureAwait(false);

            warnings.AddRange(clauseResult.Warnings);

            if (clauseResult.Clarification is not null)
            {
                return RequestClarification(clauseResult.Clarification, warnings, retried);
            }

            if (clauseResult.ErrorKind is not null)
            {
                SpecGroundingTelemetry.RecordMutateTurn(
                    clarified: false,
                    retried: retried,
                    errorKind: clauseResult.ErrorKind.Value.ToString().ToLowerInvariant());
                SpecGroundingLog.MutateRejected(
                    _logger,
                    clauseResult.ErrorKind.Value.ToString().ToLowerInvariant(),
                    clauseResult.ErrorMessage ?? "Spec grounding rejected.");
                return new SpecGroundingResult
                {
                    ErrorKind = clauseResult.ErrorKind,
                    ErrorMessage = clauseResult.ErrorMessage,
                    Warnings = warnings
                };
            }

            if (clauseResult.Mutations.Count == 0)
            {
                continue;
            }

            handledAnyClause = true;
            mutations.AddRange(clauseResult.Mutations);
            try
            {
                workingDocument = _applier.Apply(workingDocument, clauseResult.Mutations);
            }
            catch (InvalidOperationException ex)
            {
                return RejectInvalidMutation(ex, warnings, clarificationAnswer);
            }
        }

        if (answers.FirstUnconfirmedCard is { } unconfirmedCard)
        {
            return RequestClarification(unconfirmedCard, warnings, retried);
        }

        if (!handledAnyClause || mutations.Count == 0)
        {
            const string message = "The turn could not be grounded to a supported spec mutation.";
            SpecGroundingTelemetry.RecordMutateTurn(clarified: false, retried: retried, errorKind: "unresolvable");
            SpecGroundingLog.MutateRejected(_logger, "unresolvable", message);
            return new SpecGroundingResult
            {
                ErrorKind = SpecGroundingErrorKind.Unresolvable,
                ErrorMessage = message,
                Warnings = warnings
            };
        }

        SpecDocument nextDocument;
        try
        {
            nextDocument = _applier.Apply(currentSpec, mutations);
        }
        catch (InvalidOperationException ex)
        {
            return RejectInvalidMutation(ex, warnings, clarificationAnswer);
        }

        var outputDiagnostics = _validator.Validate(nextDocument, catalogSnapshot).Diagnostics;
        warnings.AddRange(outputDiagnostics.Where(diagnostic => diagnostic.Severity != SpecDiagnosticSeverity.Error));
        var outputErrors = outputDiagnostics.Where(diagnostic => diagnostic.Severity == SpecDiagnosticSeverity.Error).ToArray();
        if (outputErrors.Length > 0)
        {
            SpecGroundingTelemetry.RecordValidationFailures(outputErrors.Select(diagnostic => diagnostic.Code.ToString()));
            SpecGroundingTelemetry.RecordMutateTurn(clarified: false, retried: retried, errorKind: "invalid_mutation");
            SpecGroundingLog.MutateRejected(_logger, "invalid_mutation", outputErrors[0].Message);
            return new SpecGroundingResult
            {
                ErrorKind = SpecGroundingErrorKind.InvalidMutation,
                ErrorMessage = "The proposed mutation did not validate against the spec grammar.",
                Warnings = warnings.Concat(outputErrors).ToArray()
            };
        }

        var canonicalJson = _canonicalizer.ToJson(nextDocument);
        var renameTouchedSections = mutations.Any(static mutation => mutation.Kind == SpecMutationKind.RenameReference)
            ? DetermineChangedSections(_canonicalizer.ToJson(currentSpec), canonicalJson)
            : null;
        var touchedSections = DetermineTouchedSections(mutations, renameTouchedSections);
        var preservedSections = AllSections().Except(touchedSections, StringComparer.Ordinal).ToArray();

        SpecGroundingTelemetry.RecordMutationKinds(mutations, touchedSections);
        SpecGroundingTelemetry.RecordMutateTurn(clarified: false, retried: retried, errorKind: null);
        SpecGroundingLog.MutateCompleted(_logger, mutations.Count, 0, null);

        return new SpecGroundingResult
        {
            Mutation = new SpecMutationPlan(
                mutations.ToArray(),
                nextDocument,
                canonicalJson,
                touchedSections,
                preservedSections),
            Warnings = warnings
        };
    }

    public SpecSummary Summarize(SpecDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var started = Stopwatch.GetTimestamp();
        var summary = _summarizer.Summarize(document);
        var durationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        SpecGroundingTelemetry.RecordSummary(summary.Sections.Count, durationMs);
        SpecGroundingLog.SummarizeCompleted(_logger, summary.Sections.Count, durationMs);
        return summary;
    }

    private SpecGroundingResult RequestClarification(
        SpecClarificationEnvelope clarification,
        List<SpecDiagnostic> warnings,
        bool retried)
    {
        SpecGroundingTelemetry.RecordMutateTurn(clarified: true, retried: retried, errorKind: "ambiguous");
        SpecGroundingLog.MutateCompleted(_logger, 0, clarification.Request.Questions.Count, "ambiguous");
        return new SpecGroundingResult
        {
            Clarification = clarification,
            ErrorKind = SpecGroundingErrorKind.Ambiguous,
            ErrorMessage = "Clarification is required before the turn can be applied.",
            Warnings = warnings
        };
    }

    private SpecGroundingResult RejectInvalidMutation(
        InvalidOperationException exception,
        List<SpecDiagnostic> warnings,
        ClarificationResponse? clarificationAnswer)
    {
        var retried = clarificationAnswer is not null;
        const string message = "The proposed mutation could not be applied to the spec.";
        warnings.Add(SpecDiagnostic.Error(
            SpecDiagnosticCode.UnknownReference,
            message,
            SourceSpan.Synthetic));
        SpecGroundingTelemetry.RecordValidationFailures([SpecDiagnosticCode.UnknownReference.ToString()]);
        SpecGroundingTelemetry.RecordMutateTurn(clarified: false, retried: retried, errorKind: "invalid_mutation");
        SpecGroundingLog.MutateRejected(_logger, "invalid_mutation", exception.Message);
        return new SpecGroundingResult
        {
            ErrorKind = SpecGroundingErrorKind.InvalidMutation,
            ErrorMessage = message,
            Warnings = warnings
        };
    }

    private async Task<ClausePlanResult> PlanClauseAsync(
        SpecDocument document,
        string clause,
        SpecGroundingContext context,
        SpecClarificationAnswers answers,
        IReadOnlyList<GroundingCatalogLayer> layers,
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var lower = clause.ToLowerInvariant();

        if (TryParseRename(lower, out var rename))
        {
            if (!HasLocal(document, rename.FromId))
            {
                return ClausePlanResult.Error(
                    SpecGroundingErrorKind.Unresolvable,
                    $"Rename target '{rename.FromId}' does not exist.");
            }

            return ClausePlanResult.FromMutation(new RenameReferenceMutation(rename.FromId, rename.ToId));
        }

        if (TryParseRemoveSource(lower, out var removeSource))
        {
            return ClausePlanResult.FromMutation(new RemoveSourceMutation(removeSource));
        }

        if (TryParseRemoveCompute(lower, out var removeCompute))
        {
            return ClausePlanResult.FromMutation(new RemoveComputeMutation(removeCompute));
        }

        if (TryParseSummarySource(clause, out var sourceSummary))
        {
            return await ResolveSourceClauseAsync(
                document,
                sourceSummary.SourcePhrase,
                sourceSummary.SourceId,
                layers,
                answers).ConfigureAwait(false);
        }

        if (TryParseUseDataset(clause, out var useDataset))
        {
            return await ResolveSourceClauseAsync(
                document,
                useDataset.SourcePhrase,
                useDataset.SourceId,
                layers,
                answers).ConfigureAwait(false);
        }

        if (TryParseSummaryScope(clause, out var summaryScope))
        {
            if (!HasLocal(document, summaryScope.TargetId))
            {
                return ClausePlanResult.Error(
                    SpecGroundingErrorKind.Unresolvable,
                    $"Scope target '{summaryScope.TargetId}' does not exist.");
            }

            if (ValidateSummaryScopePredicate(document, layers, summaryScope.TargetId, summaryScope.Predicate) is { } predicateError)
            {
                return ClausePlanResult.Error(SpecGroundingErrorKind.InvalidMutation, predicateError);
            }

            return ClausePlanResult.FromMutation(
                new AddScopeClauseMutation(summaryScope.TargetId, summaryScope.Predicate));
        }

        if (TryParseOnlyClause(clause, out var onlyTail))
        {
            return ResolveOnlyClause(document, onlyTail, context, layers, answers);
        }

        if (TryParseSummaryCompute(clause, out var summaryCompute))
        {
            var step = new AddComputeMutation(
                summaryCompute.ComputeId,
                summaryCompute.OperatorName,
                summaryCompute.Inputs,
                summaryCompute.Parameters);
            if (MentionsZonalStatistics(step.OperatorName))
            {
                var binding = BuildHeavyConfirmationBinding(document, step, principal);
                var clarification = CreateHeavyConfirmation(step.OperatorName, binding);
                if (!answers.TryTake(clarification, IsAffirmative, out _))
                {
                    return ClausePlanResult.FromClarification(answers.Issue(clarification));
                }
            }

            return PlanCompute(document, step.ComputeId, step);
        }

        if (TryParseBuffer(clause, out var buffer))
        {
            if (!TryResolveTargetReference(document, buffer.Target, out var targetId))
            {
                return ClausePlanResult.Error(
                    SpecGroundingErrorKind.Unresolvable,
                    $"Buffer target '{buffer.Target}' does not match any known source or compute id.");
            }

            var unit = buffer.Unit ?? context.DefaultUnit;
            if (string.IsNullOrWhiteSpace(unit))
            {
                var clarification = CreateUnitClarification();
                if (!answers.TryTake(clarification, IsAnyAnswer, out unit))
                {
                    return ClausePlanResult.FromClarification(answers.Issue(clarification));
                }
            }

            var crs = buffer.Crs ?? context.DefaultCrs;
            if (string.IsNullOrWhiteSpace(crs))
            {
                var clarification = CreateCrsClarification();
                if (!answers.TryTake(clarification, IsAnyAnswer, out crs))
                {
                    return ClausePlanResult.FromClarification(answers.Issue(clarification));
                }
            }

            return PlanCompute(document, buffer.ComputeId, new AddComputeMutation(
                NormalizeIdentifier($"{targetId}_buffer"),
                "buffer",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["input"] = $"@{targetId}" },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["distance"] = $"{buffer.Distance}.{unit}",
                    ["crs"] = crs
                }));
        }

        if (TryParseWithin(clause, out var within))
        {
            var unit = within.Unit ?? context.DefaultUnit;
            if (string.IsNullOrWhiteSpace(unit))
            {
                var clarification = CreateUnitClarification();
                if (!answers.TryTake(clarification, IsAnyAnswer, out unit))
                {
                    return ClausePlanResult.FromClarification(answers.Issue(clarification));
                }
            }

            var crs = within.Crs ?? context.DefaultCrs;
            if (string.IsNullOrWhiteSpace(crs))
            {
                var clarification = CreateCrsClarification();
                if (!answers.TryTake(clarification, IsAnyAnswer, out crs))
                {
                    return ClausePlanResult.FromClarification(answers.Issue(clarification));
                }
            }

            var leftResolution = await ResolveSourceReferenceAsync(
                document,
                within.LeftPhrase,
                sourceIdHint: null,
                layers,
                answers).ConfigureAwait(false);
            if (!leftResolution.IsSuccess)
            {
                return leftResolution.ToClauseResult();
            }

            var leftMutations = new List<SpecMutation>();
            if (leftResolution.AddSourceMutation is not null)
            {
                leftMutations.Add(leftResolution.AddSourceMutation);
                document = _applier.Apply(document, leftMutations);
            }

            var rightResolution = await ResolveSourceReferenceAsync(
                document,
                within.RightPhrase,
                sourceIdHint: null,
                layers,
                answers).ConfigureAwait(false);
            if (!rightResolution.IsSuccess)
            {
                return rightResolution.ToClauseResult();
            }

            var mutations = new List<SpecMutation>(capacity: 4);
            if (leftResolution.AddSourceMutation is not null)
            {
                mutations.Add(leftResolution.AddSourceMutation);
            }

            if (rightResolution.AddSourceMutation is not null)
            {
                mutations.Add(rightResolution.AddSourceMutation);
            }

            var bufferStep = WithFreeComputeId(document, new AddComputeMutation(
                NormalizeIdentifier($"{rightResolution.SourceId}_buffer"),
                "buffer",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["input"] = $"@{rightResolution.SourceId}"
                },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["distance"] = $"{within.Distance}.{unit}",
                    ["crs"] = crs
                }));
            mutations.Add(bufferStep);

            mutations.Add(WithFreeComputeId(document, new AddComputeMutation(
                NormalizeIdentifier($"{leftResolution.SourceId}_within_{rightResolution.SourceId}"),
                "spatial_join",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["left"] = $"@{leftResolution.SourceId}",
                    ["right"] = $"@{bufferStep.ComputeId}"
                },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["crs"] = crs
                })));

            return ClausePlanResult.FromMutations(mutations);
        }

        if (ContainsNearAmbiguity(lower) && !HasDirectOperator(lower))
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                "'near' needs a distance. Use '<features> within <distance> of <features>'.");
        }

        if (MentionsZonalStatistics(lower))
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                "Zonal statistics need explicit inputs. Use 'runs zonal_stats as <id> on <inputs> using <parameters>'.");
        }

        if (TryParseShowMap(clause, out var map))
        {
            var layerIds = map
                .Where(id => TryResolveTargetReference(document, id, out _))
                .Select(id => id.Trim().TrimStart('@'))
                .ToList();
            if (layerIds.Count == 0)
            {
                return ClausePlanResult.Error(
                    SpecGroundingErrorKind.Unresolvable,
                    "The requested map layer does not match any known source, compute, or output id.");
            }

            return ClausePlanResult.FromMutation(new SetMapLayerMutation(layerIds));
        }

        if (TryParseViewport(clause, out var viewport))
        {
            return ClausePlanResult.FromMutation(new SetViewportMutation(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["center"] = $"{viewport.Longitude},{viewport.Latitude}",
                ["zoom"] = viewport.Zoom
            }));
        }

        if (TryParseOutput(clause, out var output))
        {
            if (!TryResolveTargetReference(document, output.Expression, out var resolvedExpression))
            {
                return ClausePlanResult.Error(
                    SpecGroundingErrorKind.Unresolvable,
                    $"Output expression '{output.Expression}' does not match any known source or compute id.");
            }

            return ClausePlanResult.FromMutation(
                new SetOutputMutation(output.OutputId, $"@{resolvedExpression}"));
        }

        if (TryParseReproject(clause, out var reproject))
        {
            if (!TryResolveTargetReference(document, reproject.Target, out var targetId))
            {
                return ClausePlanResult.Error(
                    SpecGroundingErrorKind.Unresolvable,
                    $"Reproject target '{reproject.Target}' does not match any known source or compute id.");
            }

            var crs = reproject.Crs ?? context.DefaultCrs;
            if (string.IsNullOrWhiteSpace(crs))
            {
                var clarification = CreateCrsClarification();
                if (!answers.TryTake(clarification, IsAnyAnswer, out crs))
                {
                    return ClausePlanResult.FromClarification(answers.Issue(clarification));
                }
            }

            return PlanCompute(document, reproject.ComputeId, new AddComputeMutation(
                NormalizeIdentifier($"{targetId}_reproject"),
                "reproject",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["input"] = $"@{targetId}" },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["crs"] = crs }));
        }

        return ClausePlanResult.Error(
            SpecGroundingErrorKind.Unresolvable,
            $"Clause '{clause}' does not match the supported clause grammar.");
    }

    private ClausePlanResult PlanCompute(SpecDocument document, string? explicitComputeId, AddComputeMutation step)
    {
        if (explicitComputeId is null)
        {
            return ClausePlanResult.FromMutation(WithFreeComputeId(document, step));
        }

        var namedStep = step with { ComputeId = explicitComputeId };
        var existing = document.Compute.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, explicitComputeId, StringComparison.Ordinal));
        if (existing is not null && !IsSameComputeStep(document, existing, namedStep))
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.InvalidMutation,
                $"Compute '{explicitComputeId}' already exists with different settings.");
        }

        return ClausePlanResult.FromMutation(namedStep);
    }

    // Reuses the generated id when an identical step already has it; otherwise takes the next free suffix.
    private AddComputeMutation WithFreeComputeId(SpecDocument document, AddComputeMutation step)
    {
        var candidate = step;
        for (var suffix = 2; HasLocal(document, candidate.ComputeId); suffix++)
        {
            var existing = document.Compute.FirstOrDefault(other =>
                string.Equals(other.Id, candidate.ComputeId, StringComparison.Ordinal));
            if (existing is not null && IsSameComputeStep(document, existing, candidate))
            {
                return candidate;
            }

            candidate = step with { ComputeId = $"{step.ComputeId}_{suffix}" };
        }

        return candidate;
    }

    private bool IsSameComputeStep(SpecDocument document, ComputeStep existing, AddComputeMutation step)
    {
        var withoutCompute = document with { Compute = [] };
        return string.Equals(
            _canonicalizer.ToJson(withoutCompute with { Compute = [existing] }),
            _canonicalizer.ToJson(_applier.Apply(withoutCompute, [step])),
            StringComparison.Ordinal);
    }

#pragma warning disable CA1822 // Mark members as static — kept as instance method so later refactors can log/observe without changing callers.
    private ClausePlanResult ResolveOnlyClause(
        SpecDocument document,
        string tail,
        SpecGroundingContext context,
        IReadOnlyList<GroundingCatalogLayer> layers,
        SpecClarificationAnswers answers)
#pragma warning restore CA1822
    {
        var targetId = ResolveScopeTarget(document, context, tail);
        if (targetId is null)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                "The filter turn does not identify which source should be narrowed.");
        }

        var layer = TryResolveLayerForSource(document, layers, targetId);
        if (layer is null)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                $"Source '{targetId}' does not resolve to a known catalog layer.");
        }

        var stringFields = layer.Fields
            .Where(field => field.IsString)
            .ToArray();

        if (stringFields.Length == 0)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                $"Layer '{layer.Name}' does not expose a string field that can be filtered.");
        }

        var explicitFilter = ExplicitFilterPattern().Match(tail);
        if (explicitFilter.Success)
        {
            return PlanExplicitFilter(targetId, stringFields, explicitFilter);
        }

        HashSet<string> targetWords = [.. FoldWords(targetId), .. FoldWords(layer.Name)];
        var fieldCandidates = ResolveFieldCandidates(stringFields, WithoutWords(tail, targetWords));
        var parts = tail.Split(" or ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var valueCandidates = parts
            .Select(part => ExtractFilterValue(part, targetWords))
            .Where(static value => value.Text.Length > 0)
            .DistinctBy(static value => value.Text, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (valueCandidates.Length == 0)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                NoFilterValueMessage);
        }

        FilterValue resolvedValue;
        if (valueCandidates.Length > 1)
        {
            var clarification = CreateValueClarification(valueCandidates.Select(static value => value.Text));
            if (!answers.TryTake(
                    clarification,
                    answer => valueCandidates.Any(value => string.Equals(value.Text, answer, StringComparison.OrdinalIgnoreCase)),
                    out var selection))
            {
                return ClausePlanResult.FromClarification(answers.Issue(clarification));
            }

            resolvedValue = valueCandidates.First(value => string.Equals(value.Text, selection, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            resolvedValue = valueCandidates[0];
        }

        GroundingCatalogField? field;
        if (fieldCandidates.Length > 1)
        {
            var clarification = CreateColumnClarification(fieldCandidates);
            if (!TryGetSelectedField(answers, clarification, fieldCandidates, out var selectedField))
            {
                return ClausePlanResult.FromClarification(answers.Issue(clarification));
            }

            field = selectedField;
        }
        else if (fieldCandidates.Length == 1)
        {
            field = fieldCandidates[0];
        }
        else if (stringFields.Length == 1)
        {
            field = stringFields[0];
        }
        else
        {
            var clarification = CreateColumnClarification(stringFields);
            if (!TryGetSelectedField(answers, clarification, stringFields, out var selectedFallbackField))
            {
                return ClausePlanResult.FromClarification(answers.Issue(clarification));
            }

            field = selectedFallbackField;
        }

        var filterText = resolvedValue.IsQuoted
            ? resolvedValue.Text
            : ExtractFilterValue(resolvedValue.Text, FoldWords(field.Name).ToHashSet(StringComparer.Ordinal)).Text;
        return PlanEqualsFilter(targetId, field, filterText);
    }

    private static ClausePlanResult PlanExplicitFilter(
        string targetId,
        GroundingCatalogField[] stringFields,
        Match explicitFilter)
    {
        var fieldName = explicitFilter.Groups["field"].Value;
        var field = stringFields.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.InvalidMutation,
                $"Column '{fieldName}' is not a filterable text column on '{targetId}'.");
        }

        return PlanEqualsFilter(targetId, field, Unquote(explicitFilter.Groups["value"].Value.Trim()));
    }

    private static ClausePlanResult PlanEqualsFilter(string targetId, GroundingCatalogField field, string value)
    {
        if (value.Length == 0)
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.Unresolvable,
                NoFilterValueMessage);
        }

        var predicate = $"{field.Name} = '{value.Replace("'", "''", StringComparison.Ordinal)}'";
        return ClausePlanResult.FromMutation(new AddScopeClauseMutation(targetId, predicate));
    }

    // Drops words that name the filtered source, its layer or the column (singular or plural), keeping the value words.
    // When every word names one of those, the words are the value ("only private" on Public and Private Schools).
    // A quoted value is kept verbatim.
    private static FilterValue ExtractFilterValue(string candidate, IReadOnlySet<string> nonValueWords)
    {
        var trimmed = candidate.Trim();
        if (IsQuoted(trimmed))
        {
            return new FilterValue(Unquote(trimmed), IsQuoted: true);
        }

        var valueText = WithoutWords(trimmed, nonValueWords);
        return new FilterValue(Unquote(valueText.Length > 0 ? valueText : trimmed), IsQuoted: false);
    }

    private static string WithoutWords(string text, IReadOnlySet<string> nonValueWords)
        => string.Join(
            ' ',
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(word => !nonValueWords.Contains(Singularize(word.ToLowerInvariant()))));

    private static bool IsQuoted(string text)
        => text.Length >= 2 && text[0] is '\'' or '"' && text[^1] == text[0];

    private static string Unquote(string text)
        => IsQuoted(text) ? text[1..^1] : text.Trim('\'', '"');

    private async Task<ClausePlanResult> ResolveSourceClauseAsync(
        SpecDocument document,
        string sourcePhrase,
        string? sourceIdHint,
        IReadOnlyList<GroundingCatalogLayer> layers,
        SpecClarificationAnswers answers)
    {
        var resolution = await ResolveSourceReferenceAsync(
            document,
            sourcePhrase,
            sourceIdHint,
            layers,
            answers).ConfigureAwait(false);

        return resolution.ToClauseResult();
    }

#pragma warning disable CA1822 // Mark members as static — kept as instance method so later refactors can log/observe without changing callers.
    private async Task<SourceResolution> ResolveSourceReferenceAsync(
        SpecDocument document,
        string sourcePhrase,
        string? sourceIdHint,
        IReadOnlyList<GroundingCatalogLayer> layers,
        SpecClarificationAnswers answers)
#pragma warning restore CA1822
    {
        var existing = TryMatchExistingSource(document, sourcePhrase, layers);
        if (existing is not null)
        {
            return SourceResolution.Success(existing.Id, addSourceMutation: null);
        }

        if (layers.Count == 0)
        {
            return SourceResolution.Error(
                SpecGroundingErrorKind.Unresolvable,
                $"No catalog layers are available to resolve '{sourcePhrase}'.");
        }

        var candidates = ResolveLayerCandidates(layers, sourcePhrase).ToArray();
        if (candidates.Length == 0)
        {
            return SourceResolution.Error(
                SpecGroundingErrorKind.Unresolvable,
                $"No catalog dataset matched '{sourcePhrase}'.");
        }

        if (candidates.Length > 1)
        {
            var clarification = CreateDatasetClarification(candidates);
            if (!TryGetSelectedLayer(answers, clarification, candidates, out var selectedLayer))
            {
                return SourceResolution.FromClarification(answers.Issue(clarification));
            }

            return AddCatalogSource(document, sourceIdHint, selectedLayer);
        }

        return AddCatalogSource(document, sourceIdHint, candidates[0].Layer);
    }

    private static SourceResolution AddCatalogSource(
        SpecDocument document,
        string? typedSourceId,
        GroundingCatalogLayer layer)
    {
        var explicitSourceId = typedSourceId?.ToLowerInvariant();
        if (explicitSourceId is not null && HasLocal(document, explicitSourceId))
        {
            return SourceResolution.Error(
                SpecGroundingErrorKind.InvalidMutation,
                $"Id '{explicitSourceId}' is already used in the spec.");
        }

        var layerRef = $"catalog:layer:{layer.LayerId}";
        if (explicitSourceId is null && FindSourceByRef(document, layerRef) is { } existing)
        {
            return SourceResolution.Success(existing.Id, addSourceMutation: null);
        }

        var sourceId = explicitSourceId ?? FirstFreeId(document, NormalizeIdentifier(layer.Name));
        return SourceResolution.Success(
            sourceId,
            new AddSourceMutation(sourceId, "layer", layerRef, layer.Name));
    }

    private async Task<IReadOnlyList<GroundingCatalogLayer>> LoadLayersAsync(
        List<SpecDiagnostic> warnings,
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var graphProvider = scope.ServiceProvider.GetService<IMetadataV2GraphProvider>();
            if (graphProvider is null)
            {
                return [];
            }

            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var context = ReadableMetadataCatalog.CreateAccessContext(scope.ServiceProvider, principal);
            var publications = await ReadableMetadataCatalog.GetPublicationsAsync(context, snapshot, cancellationToken).ConfigureAwait(false);
            return MetadataV2GroundingCatalog.BuildLayers(snapshot, publications);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SpecGroundingLog.CatalogUnavailable(_logger, ex.Message);
            warnings.Add(SpecDiagnostic.Warning(
                SpecDiagnosticCode.CatalogUnavailable,
                "Metadata graph is unavailable.",
                SourceSpan.Synthetic));
            return [];
        }
    }

    private static IEnumerable<string> SplitClauses(string turn)
        => SentenceBreakPattern().Split(turn)
            .Select(sentence => CollapseWhitespaceOutsideQuotes(sentence).Trim().TrimEnd('.').TrimEnd())
            .Where(clause => clause.Length > 0);

    // Every clause pattern separates words with \s+, so one space is equivalent. Collapsing runs first
    // keeps the lazy word-or-space captures from backtracking cubically over long whitespace runs.
    // Quoted literals keep their spacing: filter values must reach the spec unchanged, and the
    // word-or-space captures cannot cross a quote character.
    private static string CollapseWhitespaceOutsideQuotes(string sentence)
    {
        var builder = new StringBuilder(sentence.Length);
        var openQuote = '\0';
        foreach (var current in sentence)
        {
            var insideQuote = openQuote != '\0';
            openQuote = NextQuoteState(openQuote, current);
            var collapses = !insideQuote && char.IsWhiteSpace(current);
            if (!collapses || builder.Length == 0 || builder[^1] != ' ')
            {
                builder.Append(collapses ? ' ' : current);
            }
        }

        return builder.ToString();
    }

    // A quote opens a literal; only the same quote character closes it.
    private static char NextQuoteState(char openQuote, char current)
    {
        if (current is not ('\'' or '"'))
        {
            return openQuote;
        }

        if (openQuote == '\0')
        {
            return current;
        }

        return openQuote == current ? '\0' : openQuote;
    }

    private static bool IsOutOfScope(string clause) => OutOfScopePattern().IsMatch(clause);

    private static bool HasError(IEnumerable<SpecDiagnostic> diagnostics)
        => diagnostics.Any(diagnostic => diagnostic.Severity == SpecDiagnosticSeverity.Error);

    private static bool HasLocal(SpecDocument document, string id)
        => document.Sources.Any(source => string.Equals(source.Id, id, StringComparison.Ordinal)) ||
           document.Compute.Any(step => string.Equals(step.Id, id, StringComparison.Ordinal)) ||
           document.Outputs.Any(output => string.Equals(output.Id, id, StringComparison.Ordinal));

    private static string[] DetermineTouchedSections(
        IEnumerable<SpecMutation> mutations,
        IEnumerable<string>? renameTouchedSections = null)
    {
        var touchedSections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mutation in mutations)
        {
            if (mutation.Kind == SpecMutationKind.RenameReference)
            {
                if (renameTouchedSections is not null)
                {
                    touchedSections.UnionWith(renameTouchedSections);
                }

                continue;
            }

            touchedSections.Add(mutation.Kind switch
            {
                SpecMutationKind.AddSource or SpecMutationKind.RemoveSource => "sources",
                SpecMutationKind.AddScopeClause => "scope",
                SpecMutationKind.AddCompute or SpecMutationKind.RemoveCompute => "compute",
                SpecMutationKind.SetMapLayer or SpecMutationKind.SetViewport => "map",
                SpecMutationKind.SetOutput => "outputs",
                _ => "compute"
            });
        }

        return AllSections().Where(touchedSections.Contains).ToArray();
    }

    private static string[] AllSections() => ["sources", "scope", "compute", "map", "outputs"];

    private static string[] DetermineChangedSections(string currentCanonicalJson, string nextCanonicalJson)
    {
        using var current = JsonDocument.Parse(currentCanonicalJson);
        using var next = JsonDocument.Parse(nextCanonicalJson);

        return AllSections()
            .Where(section => !SectionsMatch(current.RootElement, next.RootElement, section))
            .ToArray();
    }

    private static bool SectionsMatch(JsonElement currentRoot, JsonElement nextRoot, string section)
    {
        var hasCurrent = currentRoot.TryGetProperty(section, out var currentSection);
        var hasNext = nextRoot.TryGetProperty(section, out var nextSection);
        if (hasCurrent != hasNext)
        {
            return false;
        }

        return !hasCurrent ||
               string.Equals(currentSection.GetRawText(), nextSection.GetRawText(), StringComparison.Ordinal);
    }

    private static bool TryResolveTargetReference(SpecDocument document, string token, out string id)
    {
        var trimmed = token.Trim().TrimStart('@');
        var match = document.Sources.Select(source => source.Id)
            .Concat(document.Compute.Select(step => step.Id))
            .Concat(document.Outputs.Select(output => output.Id))
            .FirstOrDefault(candidate => string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
        {
            id = match;
            return true;
        }

        id = string.Empty;
        return false;
    }

    private static string? ResolveScopeTarget(SpecDocument document, SpecGroundingContext context, string tail)
    {
        if (!string.IsNullOrWhiteSpace(context.TargetId) && HasLocal(document, context.TargetId))
        {
            return context.TargetId;
        }

        var matchedSource = document.Sources.FirstOrDefault(source => ContainsWords(tail, source.Id));
        if (matchedSource is not null)
        {
            return matchedSource.Id;
        }

        return document.Sources.Length == 1 ? document.Sources[0].Id : null;
    }

    private static GroundingCatalogLayer? TryResolveLayerForSource(
        SpecDocument document,
        IReadOnlyList<GroundingCatalogLayer> layers,
        string sourceId)
    {
        var source = document.Sources.FirstOrDefault(candidate => string.Equals(candidate.Id, sourceId, StringComparison.Ordinal));
        if (source is null)
        {
            return null;
        }

        var sourceRef = TryGetStringField(source.Properties, "ref");
        if (string.IsNullOrWhiteSpace(sourceRef))
        {
            return null;
        }

        if (sourceRef.StartsWith("catalog:layer:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(sourceRef["catalog:layer:".Length..], out var layerId))
        {
            return layers.FirstOrDefault(layer => layer.LayerId == layerId);
        }

        return layers.FirstOrDefault(layer => string.Equals(layer.Name, sourceRef, StringComparison.OrdinalIgnoreCase));
    }

    // A phrase naming a source in full binds to it. A phrase that only contains a source's words
    // ("main roads" against roads) binds to it unless a catalog layer carries exactly that name.
    private static Honua.Core.Features.Spec.Domain.SourceBinding? TryMatchExistingSource(
        SpecDocument document,
        string sourcePhrase,
        IReadOnlyList<GroundingCatalogLayer> layers)
    {
        var phraseWords = FoldWords(sourcePhrase);
        if (phraseWords.Length == 0)
        {
            return null;
        }

        var fullMatch = document.Sources.FirstOrDefault(source =>
            phraseWords.SequenceEqual(FoldWords(source.Id)) ||
            phraseWords.SequenceEqual(FoldWords(TryGetStringField(source.Properties, "title"))));
        if (fullMatch is not null)
        {
            return fullMatch;
        }

        if (layers.Any(layer => phraseWords.SequenceEqual(FoldWords(layer.Name))))
        {
            return null;
        }

        return document.Sources.FirstOrDefault(source =>
            ContainsWordRun(phraseWords, FoldWords(source.Id)) ||
            ContainsWordRun(FoldWords(TryGetStringField(source.Properties, "title")), phraseWords));
    }

    private static Honua.Core.Features.Spec.Domain.SourceBinding? FindSourceByRef(SpecDocument document, string sourceRef)
        => document.Sources.FirstOrDefault(source =>
            string.Equals(TryGetStringField(source.Properties, "ref"), sourceRef, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsWords(string text, string words)
        => ContainsWordRun(FoldWords(text), FoldWords(words));

    private static bool ContainsWordRun(string[] textWords, string[] wanted)
    {
        if (wanted.Length == 0)
        {
            return false;
        }

        for (var start = 0; start + wanted.Length <= textWords.Length; start++)
        {
            if (textWords.AsSpan(start, wanted.Length).SequenceEqual(wanted))
            {
                return true;
            }
        }

        return false;
    }

    // Lower-cased, singular words with identifier underscores split and leading articles dropped,
    // so "the flood zones", "Flood Zone" and flood_zones compare equal.
    private static string[] FoldWords(string text)
    {
        var words = IdentifierWordPattern().Matches(text)
            .Select(static match => Singularize(match.Value.ToLowerInvariant()))
            .ToArray();
        var leadingArticleCount = words.TakeWhile(static word => word is "the" or "a" or "an").Count();
        return words[leadingArticleCount..];
    }

    private static string TryGetStringField(ObjectExpression properties, string key)
    {
        var literal = properties.Fields
            .Where(field => string.Equals(field.Key, key, StringComparison.Ordinal))
            .Select(field => field.Value)
            .OfType<LiteralNode>()
            .FirstOrDefault(node => node.Kind == SpecTypeKind.String && !string.IsNullOrWhiteSpace(node.String));

        return literal?.String ?? string.Empty;
    }

    private static string FirstFreeId(SpecDocument document, string baseId)
    {
        if (!HasLocal(document, baseId))
        {
            return baseId;
        }

        var suffix = 2;
        while (HasLocal(document, $"{baseId}_{suffix}"))
        {
            suffix++;
        }

        return $"{baseId}_{suffix}";
    }

    private static IEnumerable<LayerMatch> ResolveLayerCandidates(
        IReadOnlyList<GroundingCatalogLayer> layers,
        string phrase)
    {
        var tokens = GroundingTokenizer.TokenizeToSet(phrase);
        var candidates = layers
            .Select(layer => new LayerMatch(layer, ScoreLayer(layer, phrase, tokens)))
            .Where(match => match.Score > 0)
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Layer.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (candidates.Length == 0)
        {
            return [];
        }

        if (candidates.Length == 1 || candidates[0].Score - candidates[1].Score >= 2)
        {
            return [candidates[0]];
        }

        return candidates
            .TakeWhile(match => Math.Abs(match.Score - candidates[0].Score) < 0.01d)
            .Take(4);
    }

    private static double ScoreLayer(GroundingCatalogLayer layer, string phrase, ICollection<string> tokens)
    {
        var score = 0d;
        if (layer.Name.Contains(phrase, StringComparison.OrdinalIgnoreCase))
        {
            score += 5;
        }

        var layerTokens = GroundingTokenizer.TokenizeToSet($"{layer.Name} {layer.Description}");
        score += tokens.Count(token => layerTokens.Contains(token));

        if (string.Equals(layer.Name, phrase, StringComparison.OrdinalIgnoreCase))
        {
            score += 10;
        }

        return score;
    }

    private static GroundingCatalogField[] ResolveFieldCandidates(GroundingCatalogField[] fields, string text)
    {
        var textTokens = GroundingTokenizer.TokenizeToSet(text);
        var matches = fields
            .Select(field => new
            {
                Field = field,
                Score = textTokens.Count(token =>
                    field.Name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                    field.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                    Singularize(token).Equals(Singularize(field.Name), StringComparison.OrdinalIgnoreCase))
            })
            .Where(entry => entry.Score > 0)
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Field.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (matches.Length == 0)
        {
            return [];
        }

        var top = matches[0].Score;
        return matches
            .Where(entry => entry.Score == top)
            .Select(entry => entry.Field)
            .ToArray();
    }

    private static bool TryResolveLayerBySelection(
        IReadOnlyList<GroundingCatalogLayer> layers,
        string selection,
        out GroundingCatalogLayer layer)
    {
        if (selection.StartsWith("catalog:layer:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(selection["catalog:layer:".Length..], out var layerId))
        {
            layer = layers.FirstOrDefault(candidate => candidate.LayerId == layerId)!;
            return layer is not null;
        }

        layer = layers.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, selection, StringComparison.OrdinalIgnoreCase))!;
        return layer is not null;
    }

    private static bool TryGetSelectedLayer(
        SpecClarificationAnswers answers,
        SpecClarificationEnvelope clarification,
        IReadOnlyList<LayerMatch> candidates,
        out GroundingCatalogLayer layer)
    {
        layer = null!;
        var candidateLayers = candidates.Select(static candidate => candidate.Layer).ToArray();
        return answers.TryTake(clarification, selection => TryResolveLayerBySelection(candidateLayers, selection, out _), out var chosen) &&
               TryResolveLayerBySelection(candidateLayers, chosen, out layer);
    }

    private static bool TryGetSelectedField(
        SpecClarificationAnswers answers,
        SpecClarificationEnvelope clarification,
        IReadOnlyList<GroundingCatalogField> candidates,
        out GroundingCatalogField field)
    {
        field = null!;
        if (!answers.TryTake(clarification, selection => FindField(candidates, selection) is not null, out var chosen))
        {
            return false;
        }

        field = FindField(candidates, chosen)!;
        return true;
    }

    private static GroundingCatalogField? FindField(IReadOnlyList<GroundingCatalogField> candidates, string name)
        => candidates.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool IsAnyAnswer(string answer) => answer.Length > 0;

    private static bool IsAffirmative(string answer)
        => string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(answer, "true", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(answer, "confirm", StringComparison.OrdinalIgnoreCase);

    private static SpecClarificationEnvelope CreateDatasetClarification(IEnumerable<LayerMatch> candidates)
    {
        var list = candidates.ToArray();
        var questionId = "dataset.selection";
        return CreateClarificationEnvelope(
            ClarificationReasonCode.AmbiguousDataset,
            questionId,
            ClarificationQuestionKind.SingleSelect,
            "Which dataset should be used?",
            list.Select(match => new ClarificationOption
            {
                Id = $"catalog:layer:{match.Layer.LayerId}",
                Label = match.Layer.Name
            }).ToArray(),
            list.Select(match => new SpecClarificationCandidate
            {
                CandidateType = "dataset",
                Id = $"catalog:layer:{match.Layer.LayerId}",
                Label = match.Layer.Name,
                CatalogRef = $"catalog:layer:{match.Layer.LayerId}",
                SchemaPreview = match.Layer.Fields
                    .Where(field => !field.IsGeometry)
                    .Take(5)
                    .Select(field => field.Name)
                    .ToArray()
            }).ToArray());
    }

    private static SpecClarificationEnvelope CreateColumnClarification(IEnumerable<GroundingCatalogField> fields)
    {
        var list = fields.ToArray();
        var questionId = "column.selection";
        return CreateClarificationEnvelope(
            ClarificationReasonCode.AmbiguousColumn,
            questionId,
            ClarificationQuestionKind.SingleSelect,
            "Which column should the filter use?",
            list.Select(field => new ClarificationOption
            {
                Id = field.Name,
                Label = field.Name
            }).ToArray(),
            list.Select(field => new SpecClarificationCandidate
            {
                CandidateType = "column",
                Id = field.Name,
                Label = field.Name,
                ColumnName = field.Name,
                TypeRef = field.Type.ToString(),
                Nullable = field.Nullable,
                Sample = field.Description
            }).ToArray());
    }

    private static SpecClarificationEnvelope CreateValueClarification(IEnumerable<string> values)
    {
        var list = values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var questionId = "value.selection";
        return CreateClarificationEnvelope(
            ClarificationReasonCode.AmbiguousFilterValue,
            questionId,
            ClarificationQuestionKind.SingleSelect,
            "Which value should the filter use?",
            list.Select(value => new ClarificationOption
            {
                Id = value,
                Label = value
            }).ToArray(),
            list.Select(value => new SpecClarificationCandidate
            {
                CandidateType = "value",
                Id = value,
                Label = value,
                Value = value
            }).ToArray());
    }

    private static SpecClarificationEnvelope CreateUnitClarification()
    {
        const string questionId = "unit.selection";
        return CreateClarificationEnvelope(
            ClarificationReasonCode.AmbiguousUnit,
            questionId,
            ClarificationQuestionKind.SingleSelect,
            "Which unit should be used?",
            UnitCandidates.Select(unit => new ClarificationOption { Id = unit, Label = unit }).ToArray(),
            UnitCandidates.Select(unit => new SpecClarificationCandidate
            {
                CandidateType = "unit",
                Id = unit,
                Label = unit,
                Unit = unit
            }).ToArray());
    }

    private static SpecClarificationEnvelope CreateCrsClarification()
    {
        const string questionId = "crs.selection";
        return CreateClarificationEnvelope(
            ClarificationReasonCode.AmbiguousCrs,
            questionId,
            ClarificationQuestionKind.SingleSelect,
            "Which projected CRS should be used?",
            CrsCandidates.Select(crs => new ClarificationOption { Id = crs, Label = crs }).ToArray(),
            CrsCandidates.Select(crs => new SpecClarificationCandidate
            {
                CandidateType = "crs",
                Id = crs,
                Label = crs,
                Crs = crs
            }).ToArray());
    }

    private static string? ValidateSummaryScopePredicate(
        SpecDocument document,
        IReadOnlyList<GroundingCatalogLayer> layers,
        string targetId,
        string predicate)
    {
        FilterExpression parsed;
        try
        {
            parsed = new Cql2Parser().Parse(predicate);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"Scope predicate is not valid CQL2: {ex.Message}";
        }

        var referencedProperties = new List<string>();
        CollectPropertyReferences(parsed, referencedProperties);
        if (referencedProperties.Count == 0)
        {
            return null;
        }

        var visibleFields = ResolveVisibleFieldNames(document, layers, targetId);
        if (visibleFields is null)
        {
            return null;
        }

        foreach (var property in referencedProperties)
        {
            if (!visibleFields.Contains(property))
            {
                return $"Scope predicate references unknown or inaccessible column '{property}' on '{targetId}'.";
            }
        }

        return null;
    }

    private static HashSet<string>? ResolveVisibleFieldNames(
        SpecDocument document,
        IReadOnlyList<GroundingCatalogLayer> layers,
        string targetId)
    {
        var layer = TryResolveLayerForSource(document, layers, targetId);
        if (layer is not null)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in layer.Fields)
            {
                names.Add(field.Name);
                if (field.IsGeometry)
                {
                    names.Add("geometry");
                    names.Add("geom");
                }
            }

            return names;
        }

        return null;
    }

    private static void CollectPropertyReferences(FilterExpression expression, List<string> target)
    {
        switch (expression)
        {
            case PropertyReference prop:
                target.Add(prop.PropertyName);
                break;
            case BinaryExpression bin:
                CollectPropertyReferences(bin.Left, target);
                CollectPropertyReferences(bin.Right, target);
                break;
            case UnaryExpression unary:
                CollectPropertyReferences(unary.Operand, target);
                break;
            case SpatialPredicate spatial:
                CollectPropertyReferences(spatial.Left, target);
                CollectPropertyReferences(spatial.Right, target);
                break;
            case SpatialDistancePredicate distance:
                CollectPropertyReferences(distance.Left, target);
                CollectPropertyReferences(distance.Right, target);
                CollectPropertyReferences(distance.Distance, target);
                break;
            case TemporalPredicate temporal:
                CollectPropertyReferences(temporal.Left, target);
                CollectPropertyReferences(temporal.Right, target);
                break;
            case ArrayPredicate array:
                CollectPropertyReferences(array.Left, target);
                CollectPropertyReferences(array.Right, target);
                break;
            case FunctionCall func:
                foreach (var arg in func.Arguments)
                {
                    CollectPropertyReferences(arg, target);
                }

                break;
            case Honua.Core.Queries.Filters.ArrayLiteral arrayLiteral:
                foreach (var element in arrayLiteral.Elements)
                {
                    CollectPropertyReferences(element, target);
                }

                break;
            case ValueList valueList:
                foreach (var value in valueList.Values)
                {
                    CollectPropertyReferences(value, target);
                }

                break;
        }
    }

    private string BuildHeavyConfirmationBinding(
        SpecDocument document,
        AddComputeMutation step,
        ClaimsPrincipal? principal)
    {
        var sb = new StringBuilder();
        sb.Append("spec=").Append(_canonicalizer.ToJson(document)).Append('\n');
        sb.Append("compute=").Append(step.ComputeId).Append('|').Append(step.OperatorName).Append('\n');
        foreach (var entry in step.Inputs.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append("input=").Append(entry.Key).Append('=').Append(entry.Value).Append('\n');
        }

        if (step.Parameters is { } parameters)
        {
            foreach (var entry in parameters.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                sb.Append("param=").Append(entry.Key).Append('=').Append(entry.Value).Append('\n');
            }
        }

        var userId = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal?.Identity?.Name
            ?? string.Empty;
        var tenantId = principal?.FindFirst("tenant_id")?.Value
            ?? principal?.FindFirst("tid")?.Value
            ?? string.Empty;
        sb.Append("caller=").Append(userId).Append('|').Append(tenantId).Append('\n');
        return sb.ToString();
    }

    private static SpecClarificationEnvelope CreateHeavyConfirmation(string operatorName, string bindingContext)
    {
        const string questionId = "heavy.confirm";
        return CreateClarificationEnvelope(
            ClarificationReasonCode.HeavyOperationConfirmation,
            questionId,
            ClarificationQuestionKind.Confirmation,
            $"Confirm that the heavy operator '{operatorName}' should be added.",
            options: null,
            candidates: [],
            bindingContext: bindingContext);
    }

    private static SpecClarificationEnvelope CreateClarificationEnvelope(
        ClarificationReasonCode reasonCode,
        string questionId,
        ClarificationQuestionKind questionKind,
        string prompt,
        IReadOnlyList<ClarificationOption>? options,
        IReadOnlyList<SpecClarificationCandidate> candidates,
        string? bindingContext = null)
    {
        var question = new ClarificationQuestion
        {
            QuestionId = questionId,
            Kind = questionKind,
            Prompt = prompt,
            Options = options
        };

        var request = new ClarificationRequest
        {
            IntentId = BuildIntentId(reasonCode, question, candidates, bindingContext),
            ReasonCodes = [reasonCode],
            Questions = [question]
        };

        return new SpecClarificationEnvelope(
            request,
            new Dictionary<string, IReadOnlyList<SpecClarificationCandidate>>(StringComparer.Ordinal)
            {
                [questionId] = candidates
            });
    }

    private static string BuildIntentId(
        ClarificationReasonCode reasonCode,
        ClarificationQuestion question,
        IReadOnlyList<SpecClarificationCandidate> candidates,
        string? bindingContext = null)
    {
        // The intent id fingerprints the outstanding clarification state so
        // stale answers cannot be rebound to a different candidate set or spec.
        var builder = new StringBuilder()
            .Append("reason=").Append(reasonCode).Append('\n')
            .Append("question=").Append(question.QuestionId).Append('\n')
            .Append("kind=").Append(question.Kind).Append('\n')
            .Append("prompt=").Append(question.Prompt).Append('\n');
        if (!string.IsNullOrEmpty(bindingContext))
        {
            builder.Append("binding=").Append(bindingContext).Append('\n');
        }

        foreach (var option in question.Options ?? [])
        {
            builder
                .Append("option=").Append(option.Id).Append('|')
                .Append(option.Label).Append('\n');
        }

        foreach (var candidate in candidates)
        {
            builder
                .Append("candidate=").Append(candidate.CandidateType).Append('|')
                .Append(candidate.Id).Append('|')
                .Append(candidate.Label).Append('|')
                .Append(candidate.CatalogRef ?? string.Empty).Append('|')
                .Append(string.Join(",", candidate.SchemaPreview ?? Array.Empty<string>())).Append('|')
                .Append(candidate.ColumnName ?? string.Empty).Append('|')
                .Append(candidate.TypeRef ?? string.Empty).Append('|')
                .Append(candidate.Nullable?.ToString() ?? string.Empty).Append('|')
                .Append(candidate.Sample ?? string.Empty).Append('|')
                .Append(candidate.Value ?? string.Empty).Append('|')
                .Append(candidate.Count?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
                .Append(candidate.Unit ?? string.Empty).Append('|')
                .Append(candidate.Crs ?? string.Empty).Append('|')
                .Append(candidate.OperatorName ?? string.Empty).Append('\n');
        }

        return SpecClarificationAnswers.IntentIdFor(builder.ToString());
    }

    private static bool MentionsZonalStatistics(string value)
        => value.Contains("zonal_stats", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("zonal stats", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("zonal statistics", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsNearAmbiguity(string value)
        => value.Contains(" near ", StringComparison.OrdinalIgnoreCase);

    private static bool HasDirectOperator(string value)
        => value.Contains("buffer", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("spatial_join", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("spatial join", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeIdentifier(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character) || character == '_')
            {
                builder.Append(character);
            }
            else if (builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        var identifier = builder.ToString().Trim('_');
        return identifier.Length == 0 ? "item" : identifier;
    }

    private static string Singularize(string value)
        => value switch
        {
            { Length: > 4 } when value.EndsWith("ies", StringComparison.OrdinalIgnoreCase) => value[..^3] + "y",
            [.., 's' or 'S', 's' or 'S'] => value,
            [_, _, .., 's' or 'S'] => value[..^1],
            _ => value,
        };

    private static bool TryParseSummarySource(string clause, out (string SourceId, string SourcePhrase) result)
    {
        var match = SummarySourcePattern().Match(clause);
        if (match.Success)
        {
            result = (match.Groups["id"].Value, match.Groups["dataset"].Value);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseUseDataset(string clause, out (string? SourceId, string SourcePhrase) result)
    {
        var match = UseDatasetPattern().Match(clause);
        if (match.Success)
        {
            result = (
                match.Groups["id"].Success ? match.Groups["id"].Value : null,
                match.Groups["dataset"].Value);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseSummaryScope(string clause, out (string TargetId, string Predicate) result)
    {
        var match = SummaryScopePattern().Match(clause);
        if (match.Success)
        {
            result = (match.Groups["target"].Value.Trim().TrimStart('@'), match.Groups["predicate"].Value.Trim());
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseRename(string clause, out (string FromId, string ToId) result)
    {
        var match = RenamePattern().Match(clause);
        if (match.Success)
        {
            result = (match.Groups["from"].Value, match.Groups["to"].Value);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseRemoveSource(string clause, out string result)
    {
        var match = RemoveSourcePattern().Match(clause);
        if (match.Success)
        {
            result = match.Groups["id"].Value;
            return true;
        }

        result = string.Empty;
        return false;
    }

    private static bool TryParseRemoveCompute(string clause, out string result)
    {
        var match = RemoveComputePattern().Match(clause);
        if (match.Success)
        {
            result = match.Groups["id"].Value;
            return true;
        }

        result = string.Empty;
        return false;
    }

    private static bool TryParseOnlyClause(string clause, out string tail)
    {
        var match = OnlyPattern().Match(clause);
        if (match.Success)
        {
            tail = match.Groups["tail"].Value.Trim();
            return true;
        }

        tail = string.Empty;
        return false;
    }

    private static bool TryParseSummaryCompute(
        string clause,
        out (string ComputeId, string OperatorName, Dictionary<string, string> Inputs, Dictionary<string, string>? Parameters) result)
    {
        var match = SummaryComputePattern().Match(clause);
        if (match.Success)
        {
            var inputs = match.Groups["inputs"].Success
                ? ParseKeyValueList(match.Groups["inputs"].Value)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var parameters = match.Groups["params"].Success
                ? ParseKeyValueList(match.Groups["params"].Value)
                : null;
            result = (match.Groups["id"].Value, match.Groups["op"].Value, inputs, parameters);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseBuffer(
        string clause,
        out (string Target, string Distance, string? Unit, string? Crs, string? ComputeId) result)
    {
        var match = BufferPattern().Match(clause);
        if (match.Success)
        {
            result = (
                match.Groups["target"].Value,
                match.Groups["distance"].Value,
                match.Groups["unit"].Success ? match.Groups["unit"].Value : null,
                match.Groups["crs"].Success ? match.Groups["crs"].Value.ToUpperInvariant() : null,
                match.Groups["id"].Success ? match.Groups["id"].Value : null);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseWithin(
        string clause,
        out (string LeftPhrase, string Distance, string? Unit, string RightPhrase, string? Crs) result)
    {
        var match = MatchWithin(WithinPattern(), clause);
        if (match.Success)
        {
            result = (
                match.Groups["left"].Value.Trim(),
                match.Groups["distance"].Value,
                match.Groups["unit"].Success ? match.Groups["unit"].Value : null,
                match.Groups["right"].Value.Trim(),
                match.Groups["crs"].Success ? match.Groups["crs"].Value.ToUpperInvariant() : null);
            return true;
        }

        result = default;
        return false;
    }

    internal static Match MatchWithin(Regex pattern, string clause)
    {
        try
        {
            return pattern.Match(clause);
        }
        catch (RegexMatchTimeoutException)
        {
            return Match.Empty;
        }
    }

    private static bool TryParseShowMap(string clause, out List<string> result)
    {
        var match = ShowMapPattern().Match(clause);
        if (match.Success)
        {
            var raw = match.Groups["layers"].Value;
            var ids = raw.Split([",", " and "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            result = ids;
            return true;
        }

        result = [];
        return false;
    }

    private static bool TryParseViewport(
        string clause,
        out (string Longitude, string Latitude, string Zoom) result)
    {
        var match = ViewportPattern().Match(clause);
        if (match.Success)
        {
            result = (
                match.Groups["lon"].Value,
                match.Groups["lat"].Value,
                match.Groups["zoom"].Value);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseOutput(string clause, out (string OutputId, string Expression) result)
    {
        var match = OutputPattern().Match(clause);
        if (match.Success)
        {
            result = (match.Groups["id"].Value, match.Groups["expr"].Value.Trim());
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryParseReproject(
        string clause,
        out (string Target, string? Crs, string? ComputeId) result)
    {
        var match = ReprojectPattern().Match(clause);
        if (match.Success)
        {
            result = (
                match.Groups["target"].Value,
                match.Groups["crs"].Success ? match.Groups["crs"].Value.ToUpperInvariant() : null,
                match.Groups["id"].Success ? match.Groups["id"].Value : null);
            return true;
        }

        result = default;
        return false;
    }

    private static Dictionary<string, string> ParseKeyValueList(string value)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var segment in value.Split(" and ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var index = segment.IndexOf('=');
            if (index <= 0)
            {
                continue;
            }

            var key = segment[..index].Trim();
            var itemValue = segment[(index + 1)..].Trim();
            if (itemValue.StartsWith("center ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            pairs[key] = itemValue;
        }

        return pairs;
    }

    [GeneratedRegex(@"(?<=[A-Za-z0-9""])\.\s+|[\r\n;]+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreakPattern();

    [GeneratedRegex(@"[A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierWordPattern();

    [GeneratedRegex(@"^(?<field>[a-z_][a-z0-9_]*)\s*=\s*(?<value>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitFilterPattern();

    [GeneratedRegex(@"\b(?:schedule|publish|deploy|dashboard|app)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OutOfScopePattern();

    [GeneratedRegex(@"^source\s+(?<id>[a-z0-9_]+)\s+uses\s+dataset\s+(?<dataset>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SummarySourcePattern();

    [GeneratedRegex(@"^(?:use|add)\s+(?<dataset>[a-z0-9_@:\-\s]+?)(?:\s+dataset)?(?:\s+as\s+(?<id>[a-z0-9_]+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UseDatasetPattern();

    [GeneratedRegex(@"^filters\s+(?<target>@?[a-z0-9_]+)\s+where\s+(?<predicate>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SummaryScopePattern();

    [GeneratedRegex(@"^rename\s+(?<from>[a-z0-9_]+)\s+to\s+(?<to>[a-z0-9_]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenamePattern();

    [GeneratedRegex(@"^(?:remove|drop)\s+source\s+(?<id>[a-z0-9_]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoveSourcePattern();

    [GeneratedRegex(@"^(?:remove|drop)\s+compute\s+(?<id>[a-z0-9_]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoveComputePattern();

    [GeneratedRegex(@"^only\s+(?<tail>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyPattern();

    [GeneratedRegex(@"^runs\s+(?<op>[a-z0-9_]+)\s+as\s+(?<id>[a-z0-9_]+)(?:\s+on\s+(?<inputs>.*?))?(?:\s+using\s+(?<params>.+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SummaryComputePattern();

    [GeneratedRegex(@"^buffer\s+(?<target>@?[a-z0-9_]+)\s+by\s+(?<distance>\d+(?:\.\d+)?)(?:\.(?<unit>km|m|mi|ft|nm)|\s+(?<unit>km|m|mi|ft|nm))?(?:\s+(?:in|using)\s+(?<crs>epsg:\d+))?(?:\s+as\s+(?<id>[a-z0-9_]+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BufferPattern();

    [GeneratedRegex(@"^(?<left>[a-z0-9_\s]+?)\s+within\s+(?<distance>\d+(?:\.\d+)?)(?:\.(?<unit>km|m|mi|ft|nm)|\s+(?<unit>km|m|mi|ft|nm))?\s+of\s+(?<right>[a-z0-9_\s]+?)(?:\s+(?:in|using)\s+(?<crs>epsg:\d+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex WithinPattern();

    [GeneratedRegex(@"^(?:show|shows|display|displays)(?:\s+layers?)?\s+(?<layers>.+?)\s+on\s+the\s+map$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowMapPattern();

    [GeneratedRegex(@"^viewport\s+center\s+(?<lon>-?\d+(?:\.\d+)?)\s+(?<lat>-?\d+(?:\.\d+)?)\s+zoom\s+(?<zoom>\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ViewportPattern();

    [GeneratedRegex(@"^output\s+(?<id>[a-z0-9_]+)\s+returns\s+(?<expr>@?[a-z0-9_\.]+(?:\(\))?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OutputPattern();

    [GeneratedRegex(@"^reproject\s+(?<target>@?[a-z0-9_]+)(?:\s+to\s+(?<crs>epsg:\d+))?(?:\s+as\s+(?<id>[a-z0-9_]+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReprojectPattern();

    private sealed record LayerMatch(GroundingCatalogLayer Layer, double Score);

    private readonly record struct FilterValue(string Text, bool IsQuoted);

    private sealed record SourceResolution
    {
        public bool IsSuccess { get; init; }

        public string SourceId { get; init; } = string.Empty;

        public AddSourceMutation? AddSourceMutation { get; init; }

        public SpecClarificationEnvelope? Clarification { get; init; }

        public SpecGroundingErrorKind? ErrorKind { get; init; }

        public string? ErrorMessage { get; init; }

        public static SourceResolution Success(string sourceId, AddSourceMutation? addSourceMutation)
            => new() { IsSuccess = true, SourceId = sourceId, AddSourceMutation = addSourceMutation };

        public static SourceResolution FromClarification(SpecClarificationEnvelope clarification)
            => new() { Clarification = clarification };

        public static SourceResolution Error(SpecGroundingErrorKind errorKind, string errorMessage)
            => new() { ErrorKind = errorKind, ErrorMessage = errorMessage };

        public ClausePlanResult ToClauseResult()
        {
            if (Clarification is not null)
            {
                return ClausePlanResult.FromClarification(Clarification);
            }

            if (ErrorKind is not null)
            {
                return ClausePlanResult.Error(ErrorKind.Value, ErrorMessage ?? string.Empty);
            }

            if (AddSourceMutation is not null)
            {
                return ClausePlanResult.FromMutation(AddSourceMutation);
            }

            return ClausePlanResult.None();
        }
    }

    private sealed record ClausePlanResult
    {
        public IReadOnlyList<SpecMutation> Mutations { get; init; } = [];

        public SpecClarificationEnvelope? Clarification { get; init; }

        public SpecGroundingErrorKind? ErrorKind { get; init; }

        public string? ErrorMessage { get; init; }

        public IReadOnlyList<SpecDiagnostic> Warnings { get; init; } = [];

        public static ClausePlanResult None() => new();

        public static ClausePlanResult FromMutation(SpecMutation mutation)
            => new() { Mutations = [mutation] };

        public static ClausePlanResult FromMutations(IReadOnlyList<SpecMutation> mutations)
            => new() { Mutations = mutations };

        public static ClausePlanResult FromClarification(SpecClarificationEnvelope clarification)
            => new() { Clarification = clarification };

        public static ClausePlanResult Error(SpecGroundingErrorKind errorKind, string message)
            => new() { ErrorKind = errorKind, ErrorMessage = message };
    }
}
