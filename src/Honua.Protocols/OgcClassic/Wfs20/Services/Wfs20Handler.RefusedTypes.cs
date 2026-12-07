// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Infrastructure.Authentication;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

// A feature type refused to the caller is left out of listings; a request that names it is refused with 403.
internal sealed partial class Wfs20Handler
{
    private const string RefusedTypeMessage = "The operation is not permitted for this resource.";

    private static async Task<ImmutableArray<WfsFeatureTypeDescriptor>> WithoutRefusedTypesAsync(
        HttpContext context,
        ImmutableArray<WfsFeatureTypeDescriptor> featureTypes,
        CancellationToken cancellationToken)
    {
        var listed = ImmutableArray.CreateBuilder<WfsFeatureTypeDescriptor>(featureTypes.Length);
        foreach (var featureType in featureTypes)
        {
            if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, featureType.Resource, cancellationToken)
                    .ConfigureAwait(false) is not null)
            {
                listed.Add(featureType);
            }
        }

        return listed.ToImmutable();
    }

    internal static IResult CreateRefusedTypeResult(HttpContext context)
        => Wfs20ErrorResults.CreateForbidden(context, "AccessDenied", RefusedTypeMessage);

    internal static IResult CreateLegacyRefusedTypeResult(string version)
        => CreateLegacyWfsException(version, "AccessDenied", RefusedTypeMessage, statusCode: StatusCodes.Status403Forbidden);
}
