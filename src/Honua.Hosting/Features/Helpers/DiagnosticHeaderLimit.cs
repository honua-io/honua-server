// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Helpers;

// Load balancers and proxies reject a response whose headers are too large, so a response header that
// carries one entry per finding must stop before it costs the client the document itself.
internal static class DiagnosticHeaderLimit
{
    internal const int MaxEntriesLength = 4096;

    internal static int CountThatFits(IEnumerable<string> headerSafeEntries, int separatorLength)
    {
        var count = 0;
        var length = 0;
        foreach (var entry in headerSafeEntries)
        {
            length += entry.Length + separatorLength;
            if (length > MaxEntriesLength)
            {
                break;
            }

            count++;
        }

        return count;
    }
}
