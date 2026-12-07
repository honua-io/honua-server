// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;

namespace Honua.Core.Features.Temporal.Services;

// Records the request's tenant on each job so the operations endpoint shows its progress to that tenant.
public sealed class TenantOwnedTemporalCorrectiveJobSink : ITemporalCorrectiveJobSink
{
    private readonly InProcessTemporalCorrectiveJobSink _inner;
    private readonly ITenantContext? _tenantContext;

    public TenantOwnedTemporalCorrectiveJobSink(InProcessTemporalCorrectiveJobSink inner, ITenantContext? tenantContext = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _tenantContext = tenantContext;
    }

    public Task<(string JobId, string Status)> SubmitAsync(
        TemporalCorrectiveJob job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        var tenantId = _tenantContext?.TenantId;
        return _inner.SubmitAsync(
            string.IsNullOrWhiteSpace(tenantId) ? job : job with { TenantId = tenantId },
            cancellationToken);
    }
}
