// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public enum ReadRestriction
{
    RowFilter,
    FieldMask
}

// Places a row filter or field mask on a layer for every caller, anonymous included, until disposed.
internal sealed class CallerReadPolicy : IAsyncDisposable
{
    private const string EveryRole = "*";
    private const string RestrictedField = "name";

    private readonly AsyncServiceScope _scope;
    private readonly ReadRestriction _restriction;
    private readonly Guid _policyId = Guid.NewGuid();

    private CallerReadPolicy(IServiceProvider services, ReadRestriction restriction)
    {
        _scope = services.CreateAsyncScope();
        _restriction = restriction;
    }

    internal static async Task<CallerReadPolicy> RestrictAsync(
        IServiceProvider services, string layerName, ReadRestriction restriction)
    {
        var policy = new CallerReadPolicy(services, restriction);
        await policy.CreateAsync(layerName);
        return policy;
    }

    public async ValueTask DisposeAsync()
    {
        if (_restriction == ReadRestriction.RowFilter)
        {
            await _scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().DeletePolicyAsync(_policyId);
        }
        else
        {
            await _scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(_policyId);
        }

        await _scope.DisposeAsync();
    }

    private async Task CreateAsync(string layerName)
    {
        if (_restriction == ReadRestriction.RowFilter)
        {
            await _scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().CreatePolicyAsync(new RlsPolicy
            {
                PolicyId = _policyId,
                Role = EveryRole,
                Service = "*",
                Layer = layerName,
                Attribute = RestrictedField,
                ClaimType = "archive-read-test-missing-claim"
            });
            return;
        }

        await _scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
        {
            PolicyId = _policyId,
            Role = EveryRole,
            Service = "*",
            Layer = layerName,
            Attribute = RestrictedField
        });
    }
}
