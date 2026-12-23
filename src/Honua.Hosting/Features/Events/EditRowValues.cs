// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Events;

// The outbox reads one value for each edited row, listed by operation in the order the writer applies the rows.
public static class EditRowValues
{
    public static Dictionary<string, IReadOnlyList<T>>? ByOperation<T>(
        IReadOnlyList<T> creates,
        IReadOnlyList<T> updates,
        IReadOnlyList<T> deletes)
    {
        var values = new Dictionary<string, IReadOnlyList<T>>(StringComparer.Ordinal);
        foreach (var (operation, rows) in new[] { ("create", creates), ("update", updates), ("delete", deletes) })
        {
            if (rows.Count > 0)
            {
                values[operation] = rows;
            }
        }

        return values.Count > 0 ? values : null;
    }
}
