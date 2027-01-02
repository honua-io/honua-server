// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed partial class HonuaFeatureService
{
    private readonly record struct PreparedGrpcEdit(EditCall Call, FeatureEditBatch Batch, GlobalIdEdit GlobalIds)
    {
        public FeatureEditBatch RequestBatch { get; init; }

        public EditGate? Gate { get; init; }

        public IReadOnlyList<FeatureEditHookRejection> InvalidRows { get; init; } = [];

        public HashSet<int> InvalidUpdates => RejectedRows(InvalidRows, FeatureEditOperationKind.Update);
    }

    private async Task<PreparedGrpcEdit> PrepareGrpcEditAsync(EditCall call)
    {
        var batch = ToEditBatch(call.Request);
        var layer = call.Layer;
        await EnsureWriteAccessAsync(call.Context, layer, batch).ConfigureAwait(false);
        EnsureDeclaredEditCapabilities(layer.Service, layer.Publication, batch);
        EnsureEditLimits(batch, _editLimits);
        // Dropped before the storability check, so a forged value of any wire type is ignored.
        batch = GrpcEditorTracking.OmitClientValues(layer.Resource, batch);
        var masked = await MaskedFieldNamesAsync(
            layer.Resource, call.Context.GetHttpContext().RequestServices, call.Context.CancellationToken).ConfigureAwait(false);
        call = call with { HidesStoredValues = masked.Count > 0 || layer.HiddenFields.Count > 0 };
        (batch, var globalIds) = await PrepareGlobalIdsAsync(call, batch).ConfigureAwait(false);
        var validated = await ValidateGrpcMutationsAsync(call, batch).ConfigureAwait(false);
        if (layer.Snapshot is { } snapshot)
        {
            var binding = snapshot.ResolveStorageBinding(layer.Publication)
                ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "The layer has no resolvable storage binding."));
            if (!FeatureStorageMapping.FromMetadata(layer.Resource, binding).SupportsManagedWritesInSchema(snapshot.ManagedFeatureSchema)
                || !await SupportsGlobalIdWritesAsync(layer, call.Context).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition,
                    "The layer's storage binding does not support managed writes."));
            }
        }
        return new PreparedGrpcEdit(call, validated.Batch, globalIds) { InvalidRows = validated.Rejections };
    }

    // One stamp per call: every layer of a multi-layer ApplyServiceEdits records the same
    // editor and time, as GeoServices applyEdits does for the service endpoint.
    private static EditorTrackingStamp CallerEditStamp(ServerCallContext context)
    {
        var http = context.GetHttpContext()
            ?? throw new InvalidOperationException("HttpContext is required for gRPC edits.");
        return GrpcEditorTracking.CallerStamp(
            ServiceDataEditorAuthorization.ResolveEditPrincipal(http).Name,
            (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
    }

    [RequiresPublishedLayerScope]
    private async Task<PreparedGrpcEdit> PrepareGrpcTargetsAsync(PreparedGrpcEdit edit, EditorTrackingStamp stamp)
    {
        var call = edit.Call;
        var batch = await ResolveGlobalIdTargetsAsync(edit, call.Context.CancellationToken)
            .ConfigureAwait(false);
        var requestBatch = batch;
        // RLS is enforced only on reads, so every update/delete target is pre-resolved through
        // the RLS-enforced reader and fails closed when hidden.
        var visible = await EnsureEditTargetsVisibleAsync(edit, batch, call.Context.CancellationToken)
            .ConfigureAwait(false);
        if (visible.MissingRows.Count > 0)
        {
            edit = edit with { InvalidRows = [.. edit.InvalidRows, .. visible.MissingRows] };
        }
        var invalidRows = edit.InvalidRows.Concat(StoredSubtypeViolations(edit, visible.Batch, visible.Stored)).ToList();
        var rules = WithInvalidRows(ApplyEditRules(call, visible.Batch, visible.Stored), invalidRows);
        requestBatch = CalculatedEventBatch(requestBatch, rules.Batch);
        var globalIds = edit.GlobalIds with
        {
            ExistingGlobalIds = StoredGlobalIds(visible.Stored, edit.GlobalIds.Field),
            UpdateObjectIds = [.. requestBatch.Updates.Select(static update => update.Id)],
        };
        // Rows the stored subtype refuses are still checked for ownership, so a caller who may not edit a row learns nothing about it.
        var owned = await ApplyOwnerPolicyAsync(edit, rules.Batch).ConfigureAwait(false);
        // Change events carry the stamped tracking values, as GeoServices events do.
        var stamped = GrpcEditorTracking.Stamp(call.Layer.Resource, owned, stamp);
        ValidateUniqueTargets(edit, rules with { Batch = stamped }, visible.Stored);
        var gate = await CheckEditGateAsync(call, rules with { Batch = stamped }, visible.Stored).ConfigureAwait(false);
        return edit with
        {
            Batch = stamped,
            Gate = gate,
            GlobalIds = globalIds,
            RequestBatch = GrpcEditorTracking.Stamp(call.Layer.Resource, requestBatch, stamp),
        };
    }

    // A refused row is never written, so it does not count as a repeated target.
    private static void ValidateUniqueTargets(
        PreparedGrpcEdit edit, FeatureEditPreparation prepared, IReadOnlyDictionary<long, Feature> storedRows)
    {
        var snapshots = ValidationSnapshots(storedRows);
        var outsideSubtypeDomain = FeatureEditGate.ValidateSubtypeDomains(
            edit.Call.Layer.Resource, prepared.Batch, row => FeatureEditGate.EffectiveAttributes(row, snapshots));
        var refused = RejectedRows(prepared.Rejections.Concat(outsideSubtypeDomain), FeatureEditOperationKind.Update);
        ValidateUniqueGlobalIds(edit.GlobalIds.Request, refused);
        ValidateUniqueUpdateTargets(prepared.Batch, refused);
    }

    // Rows rejected by validation are never written, so the owner check sees only the rows that are.
    [RequiresPublishedLayerScope]
    private async Task<FeatureEditBatch> ApplyOwnerPolicyAsync(PreparedGrpcEdit edit, FeatureEditBatch batch)
    {
        var call = edit.Call;
        var owner = await OwnerEditPolicyFieldAccess.PrepareBatchAsync(
            _featureReader, call.Layer.StorageLayerId, call.Layer.Resource.OwnerEditPolicy,
            FeatureEditGate.WithoutRejected(batch, edit.InvalidRows),
            ServiceDataEditorAuthorization.ResolveEditPrincipal(call.Context.GetHttpContext()), call.Context.CancellationToken)
            .ConfigureAwait(false);
        if (!owner.IsAllowed)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, owner.DenialReason ?? "Edit not permitted."));
        }

        var invalid = edit.InvalidRows;
        return owner.Batch with
        {
            Creates = WithRowsRestored(owner.Batch.Creates, batch.Creates, RejectedRows(invalid, FeatureEditOperationKind.Create)),
            Updates = WithRowsRestored(owner.Batch.Updates, batch.Updates, RejectedRows(invalid, FeatureEditOperationKind.Update)),
            Deletes = WithRowsRestored(owner.Batch.Deletes, batch.Deletes, RejectedRows(invalid, FeatureEditOperationKind.Delete)),
        };
    }

    private static ImmutableArray<T> WithRowsRestored<T>(
        ImmutableArray<T> kept, ImmutableArray<T> all, HashSet<int> restored)
    {
        if (restored.Count == 0)
        {
            return kept;
        }

        var next = 0;
        return [.. all.Select((feature, index) => restored.Contains(index) ? feature : kept[next++])];
    }

    private async Task<FeatureEditPreparation> ValidateGrpcMutationsAsync(
        EditCall call,
        FeatureEditBatch batch)
    {
        var geometryValidator = call.Context.GetHttpContext()?.RequestServices.GetService<IGeometryValidator>()
            ?? new WkbGeometryValidator(
                Options.Create(new LimitsOptions()),
                new Honua.Core.Features.FeatureStore.ReadOnlyProviders.ReadOnlyGeometryTopologyValidator("gRPC"),
                _logger);
        var mutationValidator = new FeatureMutationValidator(geometryValidator);
        var validation = new GrpcMutationValidation(call, mutationValidator, FeatureEditOperationKind.Create);
        var creates = await ValidateGrpcFeaturesAsync(batch.Creates, validation).ConfigureAwait(false);
        var updates = await ValidateGrpcFeaturesAsync(batch.Updates, validation with { Kind = FeatureEditOperationKind.Update })
            .ConfigureAwait(false);
        return new FeatureEditPreparation(
            batch with { Creates = creates.Features, Updates = updates.Features },
            [.. creates.Rejections, .. updates.Rejections]);
    }

    private readonly record struct GrpcMutationValidation(
        EditCall Call, FeatureMutationValidator Validator, FeatureEditOperationKind Kind);

    private readonly record struct ValidatedRows(ImmutableArray<Feature> Features, IReadOnlyList<FeatureEditHookRejection> Rejections);

    // An invalid row fails the call under rollback_on_failure; otherwise it stays in the batch, is
    // reported in its own result and is never written, as GeoServices applyEdits reports it.
    private static async Task<ValidatedRows> ValidateGrpcFeaturesAsync(
        ImmutableArray<Feature> features, GrpcMutationValidation validation)
    {
        if (features.IsDefaultOrEmpty)
        {
            return new(features.IsDefault ? ImmutableArray<Feature>.Empty : features, []);
        }
        var validated = ImmutableArray.CreateBuilder<Feature>(features.Length);
        var rejections = new List<FeatureEditHookRejection>();
        for (var index = 0; index < features.Length; index++)
        {
            var row = await ValidateGrpcRowAsync(features[index], validation).ConfigureAwait(false);
            if (row.IsValid)
            {
                validated.Add(row.Value);
                continue;
            }
            var rejection = new FeatureEditHookRejection(
                validation.Kind, index, BoundEditValidationMessage(row.ErrorMessage, "Invalid feature data."));
            if (validation.Call.Request.RollbackOnFailure)
            {
                throw RejectedRowException(rejection);
            }
            rejections.Add(rejection);
            validated.Add(features[index]);
        }
        return new(validated.MoveToImmutable(), rejections);
    }

    private static async Task<ValidationResult<Feature>> ValidateGrpcRowAsync(Feature feature, GrpcMutationValidation validation)
    {
        var resource = validation.Call.Layer.Resource;
        var geometry = feature.Geometry is { Length: > 0 } submitted
            ? await validation.Validator.ValidateGeometryAsync(resource, submitted, validation.Call.Context.CancellationToken)
                .ConfigureAwait(false)
            : GeometryMutationResult.Success(feature.Geometry);
        if (!geometry.IsValid)
        {
            return ValidationResult<Feature>.Failure(geometry.ErrorMessage ?? "Invalid geometry.");
        }
        var readBack = GrpcReadBackValues.ToStoredForms(resource, feature.Attributes);
        if (!readBack.IsValid)
        {
            return ValidationResult<Feature>.Failure(readBack.ErrorMessage!);
        }
        var attributes = validation.Kind == FeatureEditOperationKind.Update
            ? FeatureAttributeValidator.Validate(resource, readBack.Value!, UpdateOptions(
            [
                .. SubtypeDomainValidator.FieldsWithSubtypeDomain(resource, readBack.Value!),
                .. SubtypeDomainValidator.FieldsAwaitingStoredSubtype(resource, readBack.Value!),
            ]))
            : validation.Validator.ValidateAttributes(resource, readBack.Value!, ValidationExtensions.AttributeValidationMode.Strict);
        return attributes.IsValid
            ? ValidationResult<Feature>.Success(feature with { Geometry = geometry.Geometry, Attributes = attributes.Value ?? readBack.Value! })
            : ValidationResult<Feature>.Failure(attributes.ErrorMessage ?? "Invalid attributes.");
    }

    // The stored row can use a subtype without its own domain for a field, so the field's own domain applies.
    private static IEnumerable<FeatureEditHookRejection> StoredSubtypeViolations(
        PreparedGrpcEdit edit, FeatureEditBatch batch, IReadOnlyDictionary<long, Feature> storedRows)
    {
        var resource = edit.Call.Layer.Resource;
        var invalid = edit.InvalidUpdates;
        for (var index = 0; index < batch.Updates.Length; index++)
        {
            var row = batch.Updates[index];
            var awaiting = SubtypeDomainValidator.FieldsAwaitingStoredSubtype(resource, row.Attributes);
            if (awaiting.Count == 0 || invalid.Contains(index) || !storedRows.TryGetValue(row.Id, out var stored))
            {
                continue;
            }

            var submitted = row.Attributes.Where(pair => awaiting.Contains(pair.Key)).ToImmutableDictionary();
            var result = FeatureAttributeValidator.Validate(resource, submitted, UpdateOptions(
                SubtypeDomainValidator.FieldsWithSubtypeDomain(resource, FeatureEditGate.ValidationSnapshot(stored).Attributes)));
            if (!result.IsValid)
            {
                var message = edit.Call.HidesStoredValues ? FeatureEditGate.UnreadableDomainMessage : result.ErrorMessage;
                yield return new(FeatureEditOperationKind.Update, index, BoundEditValidationMessage(message, "Invalid feature data."));
            }
        }
    }

    private static AttributeValidationOptions UpdateOptions(IEnumerable<string> subtypeDomainFields)
        => new(Operation: AttributeMutationOperation.Update)
        {
            SubtypeDomainFields = subtypeDomainFields.ToHashSet(StringComparer.OrdinalIgnoreCase),
        };

    private static RpcException RejectedRowException(FeatureEditHookRejection rejection)
        => new(new Status(StatusCode.InvalidArgument, $"{RowLocation(rejection)}: {rejection.Message}"));

    private static string RowLocation(FeatureEditHookRejection rejection)
    {
        var list = rejection.Kind switch
        {
            FeatureEditOperationKind.Create => "adds",
            FeatureEditOperationKind.Update => "updates",
            _ => "deletes",
        };
        return string.Create(CultureInfo.InvariantCulture, $"{list}[{rejection.Index}]");
    }

    // Rows that failed input validation join the rule rejections, so the gate reports or rolls them back.
    private static FeatureEditPreparation WithInvalidRows(FeatureEditPreparation rules, List<FeatureEditHookRejection> invalidRows)
        => invalidRows.Count == 0
            ? rules
            : rules with
            {
                Rejections =
                [
                    .. invalidRows,
                    .. rules.Rejections.Where(rule => !invalidRows.Any(row => row.Kind == rule.Kind && row.Index == rule.Index)),
                ],
            };

    // A rejected row is never written, so it neither needs a resolvable target nor claims one.
    private static HashSet<int> RejectedRows(IEnumerable<FeatureEditHookRejection> rejections, FeatureEditOperationKind kind)
        => [.. rejections.Where(row => row.Kind == kind).Select(static row => row.Index)];

    private static string BoundEditValidationMessage(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return fallback;
        }

        var singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        const int maxLength = 240;
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength];
    }

    private static FeatureEditBatch BuildVisibleEditBatch(
        FeatureEditBatch editBatch,
        Dictionary<long, Feature> storedById)
    {
        var mergedUpdates = ImmutableArray.CreateBuilder<Feature>(editBatch.Updates.Length);
        var preconditions = ImmutableArray.CreateBuilder<FeatureEditPrecondition>();
        var guarded = new HashSet<long>();
        if (!editBatch.Preconditions.IsDefaultOrEmpty)
        {
            foreach (var existing in editBatch.Preconditions)
            {
                preconditions.Add(existing);
                guarded.Add(existing.ObjectId);
            }
        }

        foreach (var update in editBatch.Updates)
        {
            mergedUpdates.Add(storedById.TryGetValue(update.Id, out var stored)
                ? MergePartialUpdate(update, stored)
                : update);
        }

        AddSnapshotPreconditions(preconditions, guarded, storedById);

        return editBatch with
        {
            Updates = mergedUpdates.MoveToImmutable(),
            // Count is not known up front, so this builder cannot use MoveToImmutable.
            Preconditions = preconditions.ToImmutable()
        };
    }

    // Both update and delete rules read these snapshots. Bind each target to the row
    // the writer will lock so a concurrent change cannot bypass the validation.
    private static void AddSnapshotPreconditions(
        ImmutableArray<FeatureEditPrecondition>.Builder preconditions,
        HashSet<long> guarded,
        Dictionary<long, Feature> storedById)
    {
        foreach (var stored in storedById.Values)
        {
            if (!guarded.Add(stored.Id))
            {
                continue;
            }

            preconditions.Add(new FeatureEditPrecondition
            {
                ObjectId = stored.Id,
                ExpectedStateToken = FeatureStateToken.FromReadSnapshot(stored),
                MaskedFields = stored.EditValidationAttributes is { } full
                    ? full.Keys.Except(stored.Attributes.Keys, StringComparer.OrdinalIgnoreCase).ToImmutableArray()
                    : ImmutableArray<string>.Empty
            });
        }
    }

    private static List<FeatureEditHookRejection> FindMissingTargetRejections(
        FeatureEditBatch editBatch,
        HashSet<int> invalidUpdates,
        Dictionary<long, Feature> storedById)
    {
        var missing = new List<FeatureEditHookRejection>();
        for (var index = 0; index < editBatch.Updates.Length; index++)
        {
            var objectId = editBatch.Updates[index].Id;
            if (!invalidUpdates.Contains(index) && !storedById.ContainsKey(objectId))
            {
                missing.Add(new(FeatureEditOperationKind.Update, index, $"Feature with objectid {objectId} was not found."));
            }
        }

        for (var index = 0; index < editBatch.Deletes.Length; index++)
        {
            var objectId = editBatch.Deletes[index];
            if (!storedById.ContainsKey(objectId))
            {
                missing.Add(new(FeatureEditOperationKind.Delete, index, $"Feature with objectid {objectId} was not found."));
            }
        }

        return missing;
    }
}
