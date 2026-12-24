// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;

namespace Honua.Core.Features.Infrastructure.Admission;

// Not synchronized: the owner guards it together with whatever else it admits against.
public sealed class FairShareLedger
{
    private readonly Dictionary<WorkCaller, long> _held = [];
    private long _usedByAnonymous;

    public long Used { get; private set; }

    public long HeldBy(WorkCaller? caller) => caller is null ? 0 : _held.GetValueOrDefault(caller);

    public FairShareUsage UsageFor(WorkCaller? caller, long capacity)
        => new()
        {
            Capacity = capacity,
            Used = Used,
            UsedByAnonymous = _usedByAnonymous,
            HeldByCaller = HeldBy(caller),
        };

    public void Take(WorkCaller? caller, long amount) => Add(caller, amount);

    public void Return(WorkCaller? caller, long amount) => Add(caller, -amount);

    private void Add(WorkCaller? caller, long amount)
    {
        if (amount == 0)
        {
            return;
        }

        Used += amount;
        if (caller is null)
        {
            return;
        }

        if (!caller.IsSignedIn)
        {
            _usedByAnonymous += amount;
        }

        ref var held = ref CollectionsMarshal.GetValueRefOrAddDefault(_held, caller, out _);
        held += amount;
        if (held == 0)
        {
            _held.Remove(caller);
        }
    }
}
