// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.PrintingTools;

internal sealed class PrintRenderCapacityExceededException()
    : Exception(RasterRenderCapacityLimiter.CapacityExceededMessage);

internal sealed class PrintRenderConcurrencyGate
{
    internal const string CapacityExceededMessage =
        "Print rendering capacity is currently exhausted. Retry later.";

    internal const int RetryAfterSeconds = 5;

    private const int MaxConcurrentSyncRenders = 2;

    private readonly FairShareGate _gate = new(MaxConcurrentSyncRenders);

    public FairShareLease? TryAcquire() => _gate.TryEnter();
}

internal sealed class PrintQueueSlots
{
    internal const int Capacity = 32;

    private readonly FairShareGate _gate = new(Capacity);

    public FairShareLease? TryReserve() => _gate.TryEnter();
}
