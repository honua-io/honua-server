// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Core.Features.Styling.Abstractions;

// A declined lookup must use the independent catalog and registry. A completed one can
// legitimately have no style, no matching connection, or neither.
public interface IRegisteredLayerStyleLookup
{
    Task<RegisteredLayerStyle?> TryGetRegisteredLayerStyleAsync(
        LayerRegistration registration,
        int layerId,
        CancellationToken cancellationToken);
}

public sealed record RegisteredLayerStyle(LayerStyleDefinition? Style, DataConnection? Connection);

// Apply current field policies before decoding the style or registration. A declined
// batch requires the independent caller schema and style lookups.
public interface IRegisteredStylePolicyLookup
{
    Task<RegisteredLayerStyle?> TryGetStyleWithPoliciesAsync(
        ISecureConnectionRegistry registry,
        RegisteredStylePolicyQuery query,
        CancellationToken cancellationToken);
}

public sealed record RegisteredStylePolicyQuery(int LayerId, IFieldMaskPolicyStore Masks, RegisteredLayerQuery Scope)
{
    public required Action<IReadOnlyList<FieldMaskPolicy>> ApplyPolicies { get; init; }
}
