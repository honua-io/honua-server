// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Validation;

internal static partial class LayerValidationHelpers
{
    internal readonly record struct DatasetLoad(string DatasetId, int StorageLayerId, AuthorizationOperation Operation);

    // A bulk load into a dataset's table is not a protocol edit, so the declared edit capabilities of its layers do not
    // bound it; the caller's grant for the operation does, through a layer of the loaded dataset. Numbers are not unique to a
    // dataset, so the dataset is named by its id.
    internal static async Task<bool> MayLoadDatasetAsync(HttpContext context, DatasetLoad load, CancellationToken cancellationToken)
    {
        var snapshot = await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        MetadataV2Layer[] datasetLayers =
        [
            .. snapshot.PublicationsForStorageLayer(load.StorageLayerId)
                .Where(layer => string.Equals(layer.ResourceId, load.DatasetId, StringComparison.Ordinal)),
        ];
        if (datasetLayers.Length == 0)
        {
            return await MayLoadUnpublishedDatasetAsync(context, (snapshot, load), cancellationToken).ConfigureAwait(false);
        }

        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var (publication, resource, service, _) = await SelectStorageTripleAsync(
            context,
            new StorageCandidateLookup
            {
                Snapshot = snapshot,
                LayerId = load.StorageLayerId,
                Operation = load.Operation,
                Candidates = [.. datasetLayers.Where(layer => IsPublicationVisibleToTenant(snapshot, layer, tenantId))],
            },
            cancellationToken).ConfigureAwait(false);
        if (resource is null
            || await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, load.Operation, service, cancellationToken).ConfigureAwait(false) is not null)
        {
            return false;
        }

        ValidatedMetadataSnapshot.Remember(context, resource, snapshot);
        var admitted = new MetadataV2ValidationResult(true, publication, resource, service, null, snapshot);
        return (await AuthorizeDataEditorAsync(context, (admitted, load.Operation), cancellationToken).ConfigureAwait(false)).IsValid;
    }

    // Without a layer there is no grant that could name the dataset, so only an administrator may load it.
    private static async Task<bool> MayLoadUnpublishedDatasetAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, DatasetLoad Load) unpublished,
        CancellationToken cancellationToken)
        => ServiceDataEditorAuthorization.IsAdminPrincipal(context)
            && unpublished.Snapshot.Index.ResourcesById.TryGetValue(unpublished.Load.DatasetId, out var dataset)
            && await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, dataset, unpublished.Load.Operation, service: null, cancellationToken).ConfigureAwait(false) is null;

    private static async Task<MetadataV2ValidationResult> AuthorizeDataEditorAsync(
        HttpContext context,
        (MetadataV2ValidationResult Validation, AuthorizationOperation? Operation) write,
        CancellationToken cancellationToken)
    {
        var error = await RequireDataEditorGrantAsync(context, write, cancellationToken).ConfigureAwait(false)
            ?? await EnforceCanonicalServiceWriteAccessAsync(context, write, cancellationToken).ConfigureAwait(false);
        var validation = write.Validation;
        return error == null
            ? validation
            : new MetadataV2ValidationResult(false, validation.Publication, validation.Resource, validation.Service, error);
    }

    // When the caller supplies the specific operation (insert, update or delete), the data-editor grant must
    // cover that operation, so an insert-only grantee cannot update or delete. Absent an operation, any write
    // grant satisfies the gate.
    private static Task<IResult?> RequireDataEditorGrantAsync(
        HttpContext context,
        (MetadataV2ValidationResult Validation, AuthorizationOperation? Operation) write,
        CancellationToken cancellationToken)
    {
        var validation = write.Validation;
        return write.Operation is { } operation
            ? ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context, validation.Resource!, validation.Service, operation, cancellationToken)
            : ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context, validation.Resource!, validation.Service, cancellationToken);
    }
}
