// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Edit;

// Reads back rows an edit has already committed. The commit is the outcome: a cancelled,
// denied or failed readback yields the fallback so the caller still acknowledges the write.
public static class CommittedEditReadback
{
    public static async Task<T> ReadOrFallbackAsync<T>(Func<Task<T>> read, T fallback)
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return fallback;
        }
    }
}
