// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Authentication;

internal sealed class ValidatedMetadataSnapshot(MetadataV2Object resource, MetadataV2GraphSnapshot snapshot)
{
    private readonly MetadataV2Object _resource = resource;
    private readonly MetadataV2GraphSnapshot _snapshot = snapshot;
    private MetadataV2Object? _projection;

    internal static void Remember(HttpContext context, MetadataV2Object resource, MetadataV2GraphSnapshot snapshot)
        => context.Features.Set(new ValidatedMetadataSnapshot(resource, snapshot));

    // Managed readers look up the original object. Source-backed readers can receive its masked copy.
    internal static void RememberProjection(HttpContext context, MetadataV2Object original, MetadataV2Object projection)
    {
        var validated = context.Features.Get<ValidatedMetadataSnapshot>();
        if (validated is not null && ReferenceEquals(validated._resource, original))
        {
            validated._projection = projection;
        }
    }

    internal static MetadataV2GraphSnapshot? Find(HttpContext? context, MetadataV2Object resource)
    {
        var validated = context?.Features.Get<ValidatedMetadataSnapshot>();
        return validated is not null && (ReferenceEquals(validated._resource, resource)
            || (validated._projection is not null && ReferenceEquals(validated._projection, resource)))
            ? validated._snapshot
            : null;
    }
}
