// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;

namespace Honua.Server.Features.Forms;

// Runs a form submission through the same edit gate, change-event outbox and cache eviction as a protocol edit.
internal sealed class FormSubmissionEdits(
    IEditProcessor processor,
    IFeatureReader features,
    IFeatureWriter writer,
    FeatureMutationEventService events,
    ILogger<FormSubmissionEdits> logger)
{
    private const string EventProtocol = "forms";
    private const string RejectedMessage = "The submission was rejected by the target layer's edit rules.";

    public async Task<FormEditPreparation> PrepareAsync(
        HttpContext context,
        FormSubmissionEdit submission,
        CancellationToken cancellationToken)
    {
        var (target, edit) = (submission.Target, submission.Edit);
        var resource = target.Resource!;
        var storageLayerId = target.StorageLayerId!.Value;
        if (!processor.ValidateEdit(edit, resource).IsValid)
        {
            return FormEditPreparation.Refuse(FormEditRefusal.EditValidationFailed, "Submission did not satisfy target edit validation.");
        }

        if (target.ServedFromSourceTable)
        {
            // Refused before any stored-row read, which uses the managed store and would not find the row.
            throw new ReadOnlyFeatureWriteException(ManagedWriteStorage.WriteRefusal);
        }

        if (await FormTargetAttributeValidation.FindErrorAsync(
                features, new FormTargetEdit(resource, storageLayerId, edit), cancellationToken).ConfigureAwait(false) is { } fieldError)
        {
            return FormEditPreparation.Refuse(FormEditRefusal.TargetFieldRuleViolated, fieldError);
        }

        var gateTarget = new ProtocolEditGate.Target(context, resource)
        {
            LayerId = storageLayerId,
            Reader = features,
            ServiceName = target.Service!.Metadata.Name,
            PublicLayerId = target.Publication!.LayerIndex,
            StoredRows = await ReadDeletedRowAsync(storageLayerId, edit, cancellationToken).ConfigureAwait(false),
            InvalidDataFallbackMessage = RejectedMessage,
            AlwaysLoadUpdateSnapshots = false,
        };
        var gate = await ProtocolEditGate.PrepareAsync(
            gateTarget,
            processor.ToFeatureEditBatch(processor.OptimizeEdit(edit, resource), resource),
            cancellationToken).ConfigureAwait(false);
        if (gate.Ended is not null)
        {
            return gate.Rejections.Count == 0
                ? FormEditPreparation.Refuse(FormEditRefusal.OwnerEditDenied, "Edit not permitted.")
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

    public async Task<FeatureEditResult> ApplyAsync(PreparedFormEdit prepared, CancellationToken cancellationToken)
    {
        using var outboxScope = FeatureMutationOutboxScope.BeginIfNotNull(prepared.OutboxScope);
        return await writer.ApplyEditsAsync(prepared.GateTarget.LayerId, prepared.Batch, cancellationToken).ConfigureAwait(false);
    }

    // The row is already saved, so nothing here is cancelled with the request or allowed to fail the submission.
    public async Task NotifyCommittedAsync(PreparedFormEdit prepared, FeatureEditResult result, long? featureId)
    {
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
            : await features.GetAsync(storageLayerId, objectId, CancellationToken.None).ConfigureAwait(false);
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

    private async Task<IReadOnlyDictionary<long, Feature>?> ReadDeletedRowAsync(
        int storageLayerId,
        UnifiedEditRequest edit,
        CancellationToken cancellationToken)
        => edit.Deletes is { IsDefaultOrEmpty: false } deletes &&
           await features.GetAsync(storageLayerId, deletes[0], cancellationToken).ConfigureAwait(false) is { } stored
            ? new Dictionary<long, Feature> { [stored.Id] = stored }
            : null;
}

internal sealed record FormSubmissionEdit(Guid SubmissionId, FormTargetMetadataResolution Target, UnifiedEditRequest Edit)
{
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

    public bool IsPermissionDenied => Code == OwnerEditDenied;
}

internal sealed record FormEditPreparation(PreparedFormEdit? Edit, FormEditRefusal? Refusal)
{
    public static FormEditPreparation Refuse(string code, string message) => new(null, new FormEditRefusal(code, message));
}
