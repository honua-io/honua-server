// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing.Execution;

// A sink skips a batch id it has already loaded so a retry never writes twice, and says so because a new load can reuse an id by mistake.
internal static class SinkBatchReplay
{
    public static string[] Warnings(bool replayed, string batchId)
        => replayed
            ? [$"Batch '{batchId}' is already loaded, so this run wrote nothing and reports how many features that load wrote. Use a new batchId to load different features."]
            : [];

    public static (string Name, object Value)[] MarkReceipt((string Name, object Value)[] members)
        => [.. members, ("replayed", true)];
}
