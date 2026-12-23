// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private sealed record EditLayer(MetadataV2Service Service, MetadataV2Layer Publication, MetadataV2Object Resource);

    // Without an operation the caller may hold a grant for any write: the edits handler checks each edit type once the body is read.
    private static async Task<(EditLayer? Layer, IResult? Error)> AuthorizeEditLayerAsync(
        HttpContext context,
        (string ServiceId, int LayerId, AuthorizationOperation? Operation) edit,
        CancellationToken cancellationToken)
    {
        var validation = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            context.RequestServices.GetRequiredService<IResourceValidator>(),
            edit.ServiceId,
            edit.LayerId,
            context,
            logger: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return (null, validation.ErrorResult!);
        }

        var layer = new EditLayer(validation.Service!, validation.Publication!, validation.Resource!);
        var refusal = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, layer.Resource, edit.Operation ?? AuthorizationOperation.Update, layer.Service, cancellationToken).ConfigureAwait(false)
            ?? await RequireDataEditorAsync(context, layer, edit.Operation, cancellationToken).ConfigureAwait(false);
        return refusal is null ? (layer, null) : (null, refusal);
    }

    private static Task<IResult?> RequireDataEditorAsync(
        HttpContext context,
        EditLayer layer,
        AuthorizationOperation? operation,
        CancellationToken cancellationToken)
        => operation is { } required
            ? ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(context, layer.Resource, layer.Service, required, cancellationToken)
            : ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(context, layer.Resource, layer.Service, cancellationToken);
}
