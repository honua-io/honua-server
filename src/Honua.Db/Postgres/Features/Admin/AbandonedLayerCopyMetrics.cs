// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Honua.Core.Features.Infrastructure.Monitoring;

namespace Honua.Db.Postgres.Features.Admin;

internal static class AbandonedLayerCopyMetrics
{
    internal const string ReclaimedCounterName = "honua_abandoned_layer_copies_reclaimed_total";

    private static readonly Counter<long> Reclaimed = PerformanceMetrics.Meter.CreateCounter<long>(
        ReclaimedCounterName, description: "Interrupted publishes whose copied rows were removed");

    internal static void CopyReclaimed() => Reclaimed.Add(1);
}
