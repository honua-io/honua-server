// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Forms;

internal readonly record struct FormTargetEdit(MetadataV2Object Resource, int StorageLayerId, UnifiedEditRequest Edit);

// A form's own field rules never replace the target Layer's: a submission meets the same field types,
// domains and subtype domains as an edit through any other protocol.
internal static class FormTargetAttributeValidation
{
    [RequiresPublishedLayerScope]
    public static async Task<string?> FindErrorAsync(
        IFeatureReader features,
        FormTargetEdit target,
        CancellationToken cancellationToken)
    {
        var (resource, storageLayerId, edit) = target;
        var update = edit.Updates is { IsDefaultOrEmpty: false } updates ? updates[0] : (EditFeature?)null;
        var row = edit.Creates is { IsDefaultOrEmpty: false } creates ? creates[0] : update;
        if (row?.Attributes is not { } attributes)
        {
            return null;
        }

        var effective = resource.Subtypes is not null && update is { ObjectId: { } objectId }
            ? await MergeStoredRowAsync(new StoredRow(features, storageLayerId, objectId), attributes, cancellationToken).ConfigureAwait(false)
            : attributes;
        var operation = update is null ? AttributeMutationOperation.Insert : AttributeMutationOperation.Update;
        var fields = FeatureAttributeValidator.Validate(resource, attributes, new AttributeValidationOptions(
            AttributeValidationProfile.GeoServices,
            operation,
            ExactValueCoercion.CanonicalText)
        {
            SubtypeDomainFields = SubtypeDomainValidator.FieldsWithSubtypeDomain(resource, effective, operation),
        });
        if (!fields.IsValid)
        {
            return fields.ErrorMessage ?? "Submission does not meet the target layer's field rules.";
        }

        return SubtypeDomainValidator.Validate(resource, effective);
    }

    [RequiresPublishedLayerScope]
    private static async Task<IReadOnlyDictionary<string, object?>> MergeStoredRowAsync(
        StoredRow storedRow,
        IReadOnlyDictionary<string, object?> submitted,
        CancellationToken cancellationToken)
    {
        if (await storedRow.Features.GetAsync(storedRow.LayerId, storedRow.ObjectId, cancellationToken).ConfigureAwait(false) is not { } stored)
        {
            return submitted;
        }

        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in stored.Attributes.Concat(submitted))
        {
            merged[name] = value;
        }

        return merged;
    }

    private readonly record struct StoredRow(IFeatureReader Features, int LayerId, long ObjectId);
}
