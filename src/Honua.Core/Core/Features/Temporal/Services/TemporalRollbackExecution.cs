// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;

namespace Honua.Core.Features.Temporal.Services;

// Returns a layer to a checkpoint with new forward edits, and succeeds only when the layer then matches it.
public sealed class TemporalRollbackExecution(TemporalRollbackDependencies dependencies)
{
    private const string UnconfirmedEditsMessage = "The rollback's edits were not confirmed; some may have been applied.";

    private readonly ITemporalHistoryStore _historyStore = dependencies.HistoryStore;
    private readonly IFeatureWriter _featureWriter = dependencies.FeatureWriter;
    private readonly IChangeTracker _changeTracker = dependencies.ChangeTracker;
    private readonly ITemporalRollbackAnnouncer _announcer = dependencies.Announcer;

    public async Task RunAsync(TemporalRollbackSubmission submission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);

        var features = await _historyStore
            .GetRollbackFeaturesAsync(await ReadWindowAsync(submission, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
        await RetainedTemporalHistory.EnsureCoversAsync(_changeTracker, submission.Target, cancellationToken).ConfigureAwait(false);

        var blockers = TemporalRollbackBlockers.Find(TemporalRollbackScope.Of(features), submission.Resource);
        if (!blockers.IsEmpty)
        {
            throw new TemporalRollbackNotPermittedException(blockers[0].Message);
        }

        if (features.Count > 0)
        {
            await RestoreAsync(submission, features, cancellationToken).ConfigureAwait(false);
        }

        await EnsureMatchesCheckpointAsync(submission, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TemporalGenerationWindow> ReadWindowAsync(
        TemporalRollbackSubmission submission, CancellationToken cancellationToken)
        => new(
            submission.StorageLayerId,
            submission.Target.Generation,
            await _changeTracker.GetCommittedGenerationAsync(cancellationToken).ConfigureAwait(false));

    private async Task RestoreAsync(
        TemporalRollbackSubmission submission,
        IReadOnlyList<TemporalRollbackFeature> features,
        CancellationToken cancellationToken)
    {
        var result = await ApplyAsync(submission, features, cancellationToken).ConfigureAwait(false);
        if (!result.WasRolledBack)
        {
            await _announcer.InvalidateAsync(submission).ConfigureAwait(false);
        }

        EnsureApplied(result);
    }

    // A writer can fail after its commit, for example while recording the edit, so a throw leaves the layer
    // in an unknown state.
    private async Task<FeatureEditResult> ApplyAsync(
        TemporalRollbackSubmission submission,
        IReadOnlyList<TemporalRollbackFeature> features,
        CancellationToken cancellationToken)
    {
        var batch = FeatureEditBatch.Create(operations: BuildOperations(features), rollbackOnFailure: true);
        var outbox = await _announcer.CreateOutboxScopeAsync(submission, features, cancellationToken).ConfigureAwait(false);
        try
        {
            using (LayerDefinitionFilterScope.Push(submission.Publication))
            using (FeatureMutationOutboxScope.BeginIfNotNull(outbox))
            {
                return await _featureWriter
                    .ApplyEditsAsync(submission.StorageLayerId, batch, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await _announcer.InvalidateAsync(submission).ConfigureAwait(false);
            if (exception is OperationCanceledException)
            {
                throw;
            }

            throw new TemporalRollbackIncompleteException(UnconfirmedEditsMessage, exception);
        }
    }

    // Deletes go first and re-created features last, so a value that must be unique is free again when it returns.
    private static ImmutableArray<FeatureEditOperation> BuildOperations(IReadOnlyList<TemporalRollbackFeature> features)
        => features.Where(static feature => !feature.ExistedAtCheckpoint)
            .Select(static feature => FeatureEditOperation.Delete(feature.ObjectId))
            .Concat(features.Where(static feature => feature.ExistedAtCheckpoint && feature.ExistsNow)
                .Select(static feature => FeatureEditOperation.Update(CheckpointState(feature))))
            .Concat(features.Where(static feature => feature.ExistedAtCheckpoint && !feature.ExistsNow)
                .Select(static feature => FeatureEditOperation.Create(CheckpointState(feature) with { CreateUnderOwnId = true })))
            .ToImmutableArray();

    private static Feature CheckpointState(TemporalRollbackFeature feature)
        => Feature.Create(
            feature.ObjectId,
            feature.Geometry,
            feature.Attributes!.Value.EnumerateObject().ToImmutableDictionary(
                static property => property.Name,
                static property => (object?)property.Value));

    // The writer returns refused and rolled-back edits instead of throwing.
    private static void EnsureApplied(FeatureEditResult result)
    {
        if (result.IsSuccess)
        {
            return;
        }

        var reasons = result.CreateResults.Concat(result.UpdateResults).Concat(result.DeleteResults)
            .Where(static edit => !edit.IsSuccess)
            .Select(static edit => edit.ErrorMessage)
            .Distinct(StringComparer.Ordinal);
        throw new TemporalRollbackIncompleteException(
            (result.WasRolledBack
                ? "The rollback's edits were refused and no feature was changed. "
                : UnconfirmedEditsMessage + " ")
            + string.Join(" ", reasons));
    }

    private async Task EnsureMatchesCheckpointAsync(TemporalRollbackSubmission submission, CancellationToken cancellationToken)
    {
        var remaining = await _historyStore
            .MeasureRollbackAsync(await ReadWindowAsync(submission, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
        await RetainedTemporalHistory.EnsureCoversAsync(_changeTracker, submission.Target, cancellationToken).ConfigureAwait(false);
        if (remaining.DifferingFeatures > 0)
        {
            throw new TemporalRollbackIncompleteException(
                $"{remaining.DifferingFeatures} features still differ from the target checkpoint after the rollback's edits were applied. "
                + "The layer may have been edited meanwhile; plan the rollback again.");
        }
    }
}
