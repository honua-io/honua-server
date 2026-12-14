// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Authorization.Abstractions;

// Null means the reads must run separately. A completed lookup can have no matching registration.
public interface IRegisteredLayerPolicyLookup
{
    Task<RegisteredLayerPolicies?> TryGetRegisteredLayerPoliciesAsync(
        ISecureConnectionRegistry registry,
        RegisteredLayerQuery query,
        CancellationToken cancellationToken);
}

public sealed record RegisteredLayerQuery(string ConnectionId, IReadOnlyCollection<string> Services, string Layer);

public sealed record RegisteredLayerPolicies(IReadOnlyList<FieldMaskPolicy> Policies, DataConnection? Connection);

public interface IRegisteredLayerMaskSource : IFieldMaskSource
{
    Task<RegisteredLayerMasks?> TryResolveRegisteredMasksAsync(
        MetadataV2Object resource,
        LayerRegistration registration,
        CancellationToken cancellationToken);
}

public sealed record LayerRegistration(ISecureConnectionRegistry Registry, string ConnectionId);

public sealed record RegisteredLayerMasks(ImmutableArray<string> Fields, DataConnection? Connection);
