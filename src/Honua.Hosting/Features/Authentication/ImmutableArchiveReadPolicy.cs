// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Authentication;

// Archives built once for every reader cannot apply a request-specific read policy, so a caller
// whose current policy filters rows or masks fields of the source layer is refused the bytes.
internal static class ImmutableArchiveReadPolicy
{
    internal const string RefusalMessage = "This archive cannot satisfy the current read policy.";

    internal static async Task<bool> AllowsCallerAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resource);

        var services = context.RequestServices;
        var security = new LayerReadSecurityResolver(
            null,
            services.GetRequiredService<IFilterExpressionService>(),
            services.GetRequiredService<IRowLevelSecurityFilterSource>(),
            services.GetRequiredService<IFieldMaskSource>());
        var query = await security.ApplyAsync(resource, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        return query.EnforcedSqlFilter is null && query.EnforcedMaskedFields is not { IsDefaultOrEmpty: false };
    }

    internal static async Task<IResult?> RequireUnrestrictedReadAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
        => await AllowsCallerAsync(context, resource, cancellationToken).ConfigureAwait(false)
            ? null
            : StandardErrorHelpers.CreateForbidden(context, RefusalMessage);

    // A URL that bypasses the server is handed to callers the server never sees, so any row filter
    // or field mask policy naming the layer, for any role, rules it out.
    internal static async Task<bool> AnyPolicyTargetsLayerAsync(
        IServiceProvider services, string layerName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        IReadOnlyList<RlsPolicy> rowPolicies = services.GetService<IRlsPolicyStore>() is { } rows
            ? await rows.ListPoliciesAsync(cancellationToken).ConfigureAwait(false)
            : [];
        IReadOnlyList<FieldMaskPolicy> maskPolicies = services.GetService<IFieldMaskPolicyStore>() is { } masks
            ? await masks.ListPoliciesAsync(cancellationToken).ConfigureAwait(false)
            : [];
        return rowPolicies.Select(static policy => policy.Layer)
            .Concat(maskPolicies.Select(static policy => policy.Layer))
            .Any(layer => layer == "*" || string.Equals(layer, layerName, StringComparison.OrdinalIgnoreCase));
    }
}
