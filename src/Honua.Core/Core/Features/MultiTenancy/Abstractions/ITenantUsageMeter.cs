// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;

namespace Honua.Core.Features.MultiTenancy.Abstractions;

public interface ITenantUsageMeter
{
    long RecordRequest(string tenantId);

    IReadOnlyList<TenantUsageSnapshot> Snapshot();

    void RecordGpuCompute(TenantGpuComputeUsage usage)
    {
    }

    IReadOnlyList<TenantGpuUsageSnapshot> GpuSnapshot() => [];
}

public readonly record struct TenantUsageSnapshot(string TenantId, long RequestCount);

public readonly record struct TenantGpuComputeUsage(
    string TenantId,
    string JobId,
    string ProcessId,
    int GpuCount,
    double WallSeconds,
    string Status,
    int AttemptCount);

public readonly record struct TenantGpuUsageSnapshot(
    string TenantId,
    long JobCount,
    double TotalGpuSeconds);
