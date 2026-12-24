// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;

namespace Honua.Server.Features.Forms;

// Runs a form submission through the same edit gate, change-event outbox and cache eviction as a protocol edit.
internal sealed class FormSubmissionEdits(
    FormTargetStore store,
    FeatureMutationEventService events,
    ILogger<FormSubmissionEdits> logger)
{
    private const string EventProtocol = "forms";
    private const string RejectedMessage = "The submission was rejected by the target layer's edit rules.";

    // An update is guarded by the stored row it was checked against. When another writer commits first,
    // nothing was written, so the submission is checked again on the new row and written again.
    public async Task<FormEditAttempt> SubmitAsync(
        HttpContext context,
        FormSubmissionEdit submission,
        CancellationToken cancellationToken)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(submission.Target.Publication);
        var dispatch = submission.Dispatch;
        for (var attempt = 1; ; attempt++)
        {
            var (prepared, refusal) = await PrepareAsync(context, submission, cancellationToken).ConfigureAwait(false);
            if (prepared is null)
            {
                return new FormEditAttempt(null, default, refusal);
            }

            var result = await ApplyAsync(prepared, dispatch, cancellationToken).ConfigureAwait(false);
            if (!StaleSnapshotRetry.ShouldRetry(attempt, result))
            {
                return new FormEditAttempt(prepared, result, null);
            }

            dispatch.MayHaveCommitted = false;
            await StaleSnapshotRetry.DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<FormEditPreparation> PrepareAsync(
        HttpContext context,
        FormSubmissionEdit submission,
        CancellationToken cancellationToken)
        => await CheckTargetAsync(context, submission, cancellationToken).ConfigureAwait(false) is { } refused
            ? refused
            : await PassEditGateAsync(context, submission, cancellationToken).ConfigureAwait(false);

    [RequiresPublishedLayerScope]
    private async Task<FormEditPreparation?> CheckTargetAsync(
        HttpContext context,
        FormSubmissionEdit submission,
        CancellationToken cancellationToken)
    {
        var (target, edit) = (submission.Target, submission.Edit);
        var resource = target.Resource!;
        var storageLayerId = target.StorageLayerId!.Value;
        if (!store.Processor.ValidateEdit(edit, resource).IsValid)
        {
            return FormEditPreparation.Refuse(FormEditRefusal.EditValidationFailed, "Submission did not satisfy target edit validation.");
        }

        if (target.ServedFromSourceTable)
        {
            // Refused before any stored-row read, which uses the managed store and would not find the row.
            throw new ReadOnlyFeatureWriteException(ManagedWriteStorage.WriteRefusal);
        }

        // The writer addresses a row by its id alone, so a row outside the target layer is refused here.
        if (await IsTargetRowMissingAsync(storageLayerId, edit, cancellationToken).ConfigureAwait(false))
        {
            return TargetFeatureNotFound();
        }

        if (await FormTargetAttributeValidation.FindErrorAsync(
                store.Features, new FormTargetEdit(resource, storageLayerId, edit), cancellationToken).ConfigureAwait(false) is { } fieldError)
        {
            // The field error can describe the stored row, so only a caller allowed to edit that row sees it.
            return await IsOwnerDeniedAsync(context, submission, cancellationToken).ConfigureAwait(false)
                ? await RefuseDeniedAsync(storageLayerId, edit, cancellationToken).ConfigureAwait(false)
                : FormEditPreparation.Refuse(FormEditRefusal.TargetFieldRuleViolated, fieldError);
        }

        return null;
    }

    [RequiresPublishedLayerScope]
    private async Task<FormEditPreparation> PassEditGateAsync(
        HttpContext context,
        FormSubmissionEdit submission,
        CancellationToken cancellationToken)
    {
        var (target, edit) = (submission.Target, submission.Edit);
        var resource = target.Resource!;
        var storageLayerId = target.StorageLayerId!.Value;
        var gateTarget = new ProtocolEditGate.Target(context, resource)
        {
            LayerId = storageLayerId,
            Reader = store.Features,
            ServiceName = target.Service!.Metadata.Name,
            PublicLayerId = target.Publication!.LayerIndex,
            StoredRows = await ReadDeletedRowAsync(storageLayerId, edit, cancellationToken).ConfigureAwait(false),
            InvalidDataFallbackMessage = RejectedMessage,
            AlwaysLoadUpdateSnapshots = false,
        };
        var gate = await ProtocolEditGate.PrepareAsync(
            gateTarget,
            store.Processor.ToFeatureEditBatch(store.Processor.OptimizeEdit(edit, resource), resource),
            cancellationToken).ConfigureAwait(false);
        if (gate.Ended is not null)
        {
            return gate.Rejections.Count == 0
                ? await RefuseDeniedAsync(storageLayerId, edit, cancellationToken).ConfigureAwait(false)
                : FormEditPreparation.Refuse(FormEditRefusal.TargetEditRejected, gate.Rejections[0].Message);
        }

        var outboxScope = await events.ResolveOutboxScopeAsync(
            context,
            storageLayerId,
            EventProtocol,
            serviceId: gateTarget.ServiceName,
            requestId: submission.EventRequestId,
            layerSrid: resource.ReadSrid(),
            geometryChanged: submission.ChangesGeometry,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new FormEditPreparation(new PreparedFormEdit(submission, gateTarget, gate.Batch) { OutboxScope = outboxScope }, null);
    }

    [RequiresPublishedLayerScope]
    private async Task<FeatureEditResult> ApplyAsync(
        PreparedFormEdit prepared,
        FormEditDispatch dispatch,
        CancellationToken cancellationToken)
    {
        using var outboxScope = FeatureMutationOutboxScope.BeginIfNotNull(prepared.OutboxScope);
        dispatch.MayHaveCommitted = true;
        try
        {
            return await store.Writer.ApplyEditsAsync(prepared.GateTarget.LayerId, prepared.Batch, cancellationToken).ConfigureAwait(false);
        }
        catch (ReadOnlyFeatureWriteException)
        {
            // This provider contract guarantees that no mutation was dispatched.
            dispatch.MayHaveCommitted = false;
            throw;
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<bool> IsOwnerDeniedAsync(
        HttpContext context,
        FormSubmissionEdit submission,
        CancellationToken cancellationToken)
    {
        var targetFeatureId = TargetFeatureId(submission.Edit);
        var decision = await OwnerEditPolicyFieldAccess.AuthorizeAsync(
            store.Features,
            submission.Target.StorageLayerId!.Value,
            targetFeatureId,
            submission.Target.Resource!.OwnerEditPolicy,
            targetFeatureId is null ? AttributeRuleEditEvent.Insert : AttributeRuleEditEvent.Update,
            ServiceDataEditorAuthorization.ResolveEditPrincipal(context),
            cancellationToken).ConfigureAwait(false);
        return !decision.IsAllowed;
    }

    [RequiresPublishedLayerScope]
    private async Task<FormEditPreparation> RefuseDeniedAsync(
        int storageLayerId,
        UnifiedEditRequest edit,
        CancellationToken cancellationToken)
        => await IsTargetRowMissingAsync(storageLayerId, edit, cancellationToken).ConfigureAwait(false)
            ? TargetFeatureNotFound()
            : FormEditPreparation.Refuse(FormEditRefusal.OwnerEditDenied, "Edit not permitted.");

    // A row outside the layer's filter, or hidden by row security, reads as missing.
    [RequiresPublishedLayerScope]
    private async Task<bool> IsTargetRowMissingAsync(
        int storageLayerId,
        UnifiedEditRequest edit,
        CancellationToken cancellationToken)
        => TargetFeatureId(edit) is { } featureId &&
           await store.Features.GetAsync(storageLayerId, featureId, cancellationToken).ConfigureAwait(false) is null;

    private static FormEditPreparation TargetFeatureNotFound()
        => FormEditPreparation.Refuse(FormEditRefusal.TargetFeatureNotFound, "The target feature was not found.");

    private static long? TargetFeatureId(UnifiedEditRequest edit)
        => edit.Updates is { IsDefaultOrEmpty: false } updates ? updates[0].ObjectId
            : edit.Deletes is { IsDefaultOrEmpty: false } deletes ? deletes[0]
            : null;

    // The row is already saved, so nothing here is cancelled with the request or allowed to fail the submission.
    public async Task NotifyCommittedAsync(PreparedFormEdit prepared, FeatureEditResult result, long? featureId)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(prepared.Submission.Target.Publication);
        try
        {
            await ProtocolEditGate.RunAfterAsync(prepared.GateTarget, prepared.Batch, result).ConfigureAwait(false);
            await events.InvalidatePublishedLayerAsync(prepared.Submission.Target.Publication!, prepared.GateTarget.LayerId).ConfigureAwait(false);
            await PublishWithoutOutboxAsync(prepared, featureId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FormSubmissionLog.CommittedEditNotificationFailed(logger, ex, prepared.Submission.SubmissionId);
        }
    }

    [RequiresPublishedLayerScope]
    private async Task PublishWithoutOutboxAsync(PreparedFormEdit prepared, long? featureId)
    {
        if (events.OutboxEnabled || featureId is not { } objectId)
        {
            return;
        }

        var storageLayerId = prepared.GateTarget.LayerId;
        var kind = FeatureEditRows.Enumerate(prepared.Batch)[0].Kind;
        var stored = kind == FeatureEditOperationKind.Delete
            ? null
            : await store.Features.GetAsync(storageLayerId, objectId, CancellationToken.None).ConfigureAwait(false);
        await events.PublishAsync(
            prepared.GateTarget.Context!,
            storageLayerId,
            objectId,
            kind.ToString().ToLowerInvariant(),
            EventProtocol,
            CancellationToken.None,
            mutationFeature: stored,
            serviceId: prepared.GateTarget.ServiceName,
            requestId: prepared.Submission.EventRequestId,
            geometryChanged: prepared.Submission.ChangesGeometry,
            layerSrid: prepared.GateTarget.Resource.ReadSrid()).ConfigureAwait(false);
    }

    [RequiresPublishedLayerScope]
    private async Task<IReadOnlyDictionary<long, Feature>?> ReadDeletedRowAsync(
        int storageLayerId,
        UnifiedEditRequest edit,
        CancellationToken cancellationToken)
        => edit.Deletes is { IsDefaultOrEmpty: false } deletes &&
           await store.Features.GetAsync(storageLayerId, deletes[0], cancellationToken).ConfigureAwait(false) is { } stored
            ? new Dictionary<long, Feature> { [stored.Id] = stored }
            : null;
}

internal sealed record FormSubmissionEdit(Guid SubmissionId, FormTargetMetadataResolution Target, UnifiedEditRequest Edit)
{
    public required FormEditDispatch Dispatch { get; init; }

    public string EventRequestId => SubmissionId.ToString("D");

    public bool ChangesGeometry
        => (Edit.Creates is { IsDefaultOrEmpty: false } creates && creates[0].Geometry is not null) ||
           (Edit.Updates is { IsDefaultOrEmpty: false } updates && updates[0].Geometry is not null);
}

internal sealed record PreparedFormEdit(FormSubmissionEdit Submission, ProtocolEditGate.Target GateTarget, FeatureEditBatch Batch)
{
    public FeatureMutationOutboxScopeData? OutboxScope { get; init; }
}

internal sealed record FormEditRefusal(string Code, string Message)
{
    public const string EditValidationFailed = "editValidationFailed";
    public const string TargetFieldRuleViolated = "targetFieldRuleViolated";
    public const string TargetEditRejected = "targetEditRejected";
    public const string OwnerEditDenied = "ownerEditDenied";
    public const string TargetFeatureNotFound = "targetFeatureNotFound";

    public bool IsPermissionDenied => Code == OwnerEditDenied;
}

// The target layer's edit rules, stored rows and writer.
internal sealed class FormTargetStore(IEditProcessor processor, IFeatureReader features, IFeatureWriter writer)
{
    public IEditProcessor Processor { get; } = processor;

    public IFeatureReader Features { get; } = features;

    public IFeatureWriter Writer { get; } = writer;
}

// Tells the submission's error handling whether a write may have been saved, even when the edit throws.
internal sealed class FormEditDispatch
{
    public bool MayHaveCommitted { get; set; }
}

// Edit is the batch that was last sent to the writer; it is null when the submission was refused.
internal sealed record FormEditAttempt(PreparedFormEdit? Edit, FeatureEditResult Result, FormEditRefusal? Refusal)
{
    public bool LostToConcurrentWrite
        => !Result.MayHaveCommitted &&
           (EditOperationResult.AnyPreconditionFailure(Result.UpdateResults) ||
            EditOperationResult.AnyPreconditionFailure(Result.DeleteResults));
}

internal sealed record FormEditPreparation(PreparedFormEdit? Edit, FormEditRefusal? Refusal)
{
    public static FormEditPreparation Refuse(string code, string message) => new(null, new FormEditRefusal(code, message));
}
