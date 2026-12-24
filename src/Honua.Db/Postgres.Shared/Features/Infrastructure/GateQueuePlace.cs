// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Infrastructure;

// One request's place in the gate queue. A read resolves its policies and registration in small
// lookups before it reads features. Those lookups keep the place the request already waited for, so
// it does not start again behind later arrivals. Every step still takes its own slot. A kept place
// is good for the next step only, and a wait at the back covers a limited number of steps, so one
// wait never buys a second feature read or an unlimited run of lookups.
internal sealed class GateQueuePlace(QueryConcurrencyGate gate)
{
    // Covers role grants, masks, registration, managed-table check, policies, then the read. A caller with
    // roles on a layer that several services publish can need more mask lookups, and then waits at the back again.
    internal const int MaxFollowUpSteps = 5;

    private readonly object _sync = new();
    private bool _kept;
    private int _followUpStepsLeft;

    public Task<bool> WaitAsync(CancellationToken cancellationToken)
        => gate.WaitAsync(TakePosition(), cancellationToken);

    public void Keep()
    {
        lock (_sync)
        {
            _kept = true;
        }
    }

    private GateQueuePosition TakePosition()
    {
        lock (_sync)
        {
            var followsUp = _kept && _followUpStepsLeft > 0;
            _kept = false;
            _followUpStepsLeft = followsUp ? _followUpStepsLeft - 1 : MaxFollowUpSteps;
            return followsUp ? GateQueuePosition.AheadOfArrivals : GateQueuePosition.Back;
        }
    }
}
