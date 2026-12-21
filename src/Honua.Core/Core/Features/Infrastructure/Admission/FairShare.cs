// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Admission;

public readonly record struct FairShareUsage
{
    public required long Capacity { get; init; }

    public long Used { get; init; }

    public long UsedByAnonymous { get; init; }

    public long HeldByCaller { get; init; }
}

// Splits one bounded resource between its callers. Anonymous callers together hold at most half and
// never the last of it, so a pool of one is kept for signed-in callers and server work. Within its class
// a caller may hold only as much as it leaves open to others: a caller alone gets about half the pool,
// and a newcomer still finds room.
public static class FairShare
{
    private const int AnonymousDivisor = 2;
    private const int SignedInReserveDivisor = 8;

    public static bool Admits(WorkCaller? caller, FairShareUsage usage, long amount)
        => caller is null
            ? amount <= usage.Capacity - usage.Used
            : usage.HeldByCaller + amount <= OpenTo(caller, usage);

    public static long OpenTo(WorkCaller? caller, FairShareUsage usage)
    {
        var free = usage.Capacity - usage.Used;
        return caller is null || caller.IsSignedIn
            ? free
            : Math.Min(AnonymousCapacity(usage.Capacity) - usage.UsedByAnonymous, free - SignedInReserve(usage.Capacity));
    }

    private static long AnonymousCapacity(long capacity) => Math.Max(1, capacity / AnonymousDivisor);

    private static long SignedInReserve(long capacity) => Math.Max(1, capacity / SignedInReserveDivisor);
}
