// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog;

// While a key change rolls out, servers still holding the retired key append to the chain between rows signed with the
// newer key. A retired key stays usable for that overlap and is then closed for the rest of the chain, whatever time a
// later row claims. Every time read here is covered by the signature of its own row.
// Key age 0 is the current key; each older key has the next higher age.
internal sealed class AuditChainKeyRotation
{
    internal static readonly TimeSpan RetiredKeyOverlap = TimeSpan.FromHours(1);

    private readonly Dictionary<int, DateTimeOffset> _closesAtByKeyAge = [];

    public bool TryAccept(int keyAge, DateTimeOffset signedAt, int keyCount)
    {
        if (IsClosed(keyAge, signedAt))
        {
            return false;
        }

        for (var olderKeyAge = keyAge + 1; olderKeyAge < keyCount; olderKeyAge++)
        {
            RecordNewerRow(olderKeyAge, signedAt);
        }

        return true;
    }

    public bool IsClosed(int keyAge, DateTimeOffset at)
        => _closesAtByKeyAge.TryGetValue(keyAge, out var closesAt) && at > closesAt;

    private void RecordNewerRow(int keyAge, DateTimeOffset signedAt)
    {
        if (!_closesAtByKeyAge.TryGetValue(keyAge, out var closesAt))
        {
            _closesAtByKeyAge[keyAge] = signedAt + RetiredKeyOverlap;
        }
        else if (signedAt > closesAt)
        {
            _closesAtByKeyAge[keyAge] = DateTimeOffset.MinValue;
        }
    }
}
