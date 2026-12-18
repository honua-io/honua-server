// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;

namespace Honua.Core.Features.Authorization.Abstractions;

public interface ICombinedReadPolicyStore
{
    bool CanResolveWith(IFieldMaskPolicyStore fieldStore);

    Task<EffectiveReadPolicies> GetEffectiveReadPoliciesAsync(
        IFieldMaskPolicyStore fieldStore,
        IReadOnlyList<string> roles,
        IReadOnlyCollection<string> services,
        string layer,
        CancellationToken cancellationToken = default);
}

public interface ILayerRlsPolicyLookup
{
    Task<bool> HasPoliciesForLayerAsync(
        IReadOnlyCollection<string> services,
        string layer,
        CancellationToken cancellationToken = default);

    Task<bool> HasScopedNamedRolePoliciesForLayerAsync(
        IReadOnlyCollection<string> services,
        string layer,
        CancellationToken cancellationToken = default);
}

public interface ILayerFieldMaskPolicyLookup
{
    Task<IReadOnlyList<FieldMaskPolicy>> GetPoliciesForLayerAsync(
        IReadOnlyCollection<string> services,
        string layer,
        CancellationToken cancellationToken = default);
}

public readonly record struct EffectiveReadPolicies(
    IReadOnlyList<RlsPolicy> RowPolicies,
    IReadOnlyList<FieldMaskPolicy> FieldPolicies)
{
    public bool HasAnyLayerRowPolicies { get; init; }

    public bool HasScopedNamedRoleRowPolicies { get; init; }

    public IReadOnlyList<FieldMaskPolicy>? AllLayerFieldPolicies { get; init; }
}
