// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.AuditLog;

// Knows whether the chain head this server should keep outside the database is there and up to date.
internal sealed class AuditChainHeadPublication(IOptions<AuditChainVerificationOptions> options, TimeProvider clock)
{
    // A first pass normally publishes within seconds of starting.
    internal static readonly TimeSpan FirstHeadAllowance = TimeSpan.FromMinutes(15);

    // One failure leaves the previous head in place and is retried by the next pass.
    private const int RepeatedFailures = 2;

    private readonly Lock _gate = new();
    private DateTimeOffset? _firstHeadDueAt;
    private bool _headIsOutside;
    private int _failuresInARow;

    public bool AwaitsHead
    {
        get
        {
            lock (_gate)
            {
                return _firstHeadDueAt is not null && !_headIsOutside;
            }
        }
    }

    public void Expect()
    {
        lock (_gate)
        {
            _firstHeadDueAt = clock.GetUtcNow() + options.Value.InitialDelay + FirstHeadAllowance;
        }
    }

    public void RecordFound()
    {
        lock (_gate)
        {
            _headIsOutside = true;
        }
    }

    public void RecordMissing()
    {
        lock (_gate)
        {
            _headIsOutside = false;
        }
    }

    public void RecordUpToDate()
    {
        lock (_gate)
        {
            _headIsOutside = true;
            _failuresInARow = 0;
        }
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            _failuresInARow++;
        }
    }

    // Null when nothing is wrong, or when this server publishes no head.
    public string? DescribeProblem()
    {
        lock (_gate)
        {
            if (_firstHeadDueAt is not { } dueAt)
            {
                return null;
            }

            if (_headIsOutside)
            {
                return _failuresInARow >= RepeatedFailures
                    ? "Repeated attempts to read or update the published chain head failed, so it may be out of date."
                    : null;
            }

            return clock.GetUtcNow() >= dueAt
                ? "No published chain head has been confirmed since this server started, so the check covers only the rows in the database."
                : null;
        }
    }
}
