// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.LayerUsage;

internal sealed class LayerUsageDropCounter
{
    private long _total;

    public long Total => Interlocked.Read(ref _total);

    public long Add(int count) => Interlocked.Add(ref _total, count);

    // Returns the new total when it deserves a log line: the first drop and each doubling after it,
    // so a long outage does not write a line per sample.
    public long? AddAndGetTotalToLog(int count)
    {
        var total = Add(count);
        var before = total - count;
        return before == 0 || long.Log2(total) != long.Log2(before) ? total : null;
    }
}
