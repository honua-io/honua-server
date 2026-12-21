// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Validation;

internal static partial class LayerValidationHelpers
{
    // A bulk load into the layer's table is not a protocol edit, so the layer's declared edit capabilities do not
    // bound it; the caller's grant for the operation does.
    internal static async Task<MetadataV2ValidationResult> ValidateLayerLoadAccessV2Async(
        HttpContext context,
        (int LayerId, AuthorizationOperation Operation) load,
        CancellationToken cancellationToken)
    {
        var validation = await ValidateLayerWithAccessV2CoreAsync(
            context,
            load.LayerId,
            ValidationProtocol.OgcFeatures,
            AccessScope.Write,
            requiredProtocol: null,
            load.Operation,
            cancellationToken).ConfigureAwait(false);
        return validation.IsValid
            ? await AuthorizeDataEditorAsync(context, (validation, load.Operation), cancellationToken).ConfigureAwait(false)
            : validation;
    }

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
