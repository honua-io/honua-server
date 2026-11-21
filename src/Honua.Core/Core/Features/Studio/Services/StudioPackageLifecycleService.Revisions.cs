// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;

namespace Honua.Core.Features.Studio.Services;

public sealed partial class StudioPackageLifecycleService
{
    public async Task<StudioDraftRevision?> GetDraftRevisionAsync(
        Guid draftId,
        long generation,
        CancellationToken cancellationToken = default)
    {
        if (generation < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(generation), "Draft revision generation must be positive.");
        }

        using var activity = ActivitySource.StartActivity("studio.package.draft.revision.get");
        activity?.SetTag("studio.draft.id", draftId.ToString("D"));
        activity?.SetTag("studio.draft.revision.generation", generation);
        return await _store.GetDraftRevisionAsync(draftId, generation, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StudioDraftRevisionSummary>> ListDraftRevisionsAsync(
        StudioDraftRevisionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var activity = ActivitySource.StartActivity("studio.package.draft.revision.list");
        activity?.SetTag("studio.draft.id", query.DraftId.ToString("D"));
        return await _store.ListDraftRevisionsAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StudioPackageDraft?> RestoreDraftRevisionAsync(
        RestoreStudioDraftRevisionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TargetGeneration < 1 || command.ExpectedGeneration < 1)
        {
            throw new ArgumentException("Both targetGeneration and expectedGeneration must be positive.", nameof(command));
        }

        using var activity = ActivitySource.StartActivity("studio.package.draft.revision.restore");
        activity?.SetTag("studio.draft.id", command.DraftId.ToString("D"));
        activity?.SetTag("studio.draft.revision.target_generation", command.TargetGeneration);
        activity?.SetTag("studio.draft.expected_generation", command.ExpectedGeneration);

        var existing = await _store.GetDraftAsync(command.DraftId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        var stored = await ApplyRevisionRestoreAsync(existing, command, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("studio.validation.status", stored?.Validation.Status.ToString());
        return stored;
    }

    private async Task<StudioPackageDraft?> ApplyRevisionRestoreAsync(
        StudioPackageDraft existing,
        RestoreStudioDraftRevisionCommand command,
        CancellationToken cancellationToken)
    {
        if (existing.Generation != command.ExpectedGeneration)
        {
            throw new InvalidOperationException("Stale draft generation; refresh and retry.");
        }

        var revision = await _store.GetDraftRevisionAsync(command.DraftId, command.TargetGeneration, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException(
                $"Studio draft revision '{command.TargetGeneration}' was not found for draft '{command.DraftId:D}'.");

        var envelope = NormalizeEnvelope(revision.Envelope);
        var validation = _validator.Validate(envelope);
        var restored = existing with
        {
            Family = envelope.Family,
            Envelope = envelope with { Validation = validation },
            Validation = validation,
            Generation = command.ExpectedGeneration,
            UpdatedBy = command.ActorId,
            UpdatedAt = _timeProvider.GetUtcNow(),
        };

        return await _store.UpdateDraftAsync(restored, cancellationToken).ConfigureAwait(false);
    }
}
