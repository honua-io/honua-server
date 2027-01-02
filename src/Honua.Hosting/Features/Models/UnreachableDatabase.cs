// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Resilience;

namespace Honua.Infrastructure.Models;

// Remembers on the request that it failed because no database server answered, so that operations findings can tell
// an outage of the database from a fault of the one layer that was asked for.
internal static class UnreachableDatabase
{
    private const string ItemKey = "Honua.UnreachableDatabase";

    internal static void Mark(HttpContext context) => context.Items[ItemKey] = true;

    // A full connection pool or a slow answer is not an outage: the server was there.
    internal static void MarkWhenCausedBy(HttpContext context, Exception cause)
    {
        if (ExceptionMapper.IsTransientDatabaseFailure(cause)
            && !StartupDatabaseResilience.IsConnectionPoolExhausted(cause)
            && !StartupDatabaseResilience.IsDatabaseAnswerTimeout(cause))
        {
            Mark(context);
        }
    }

    internal static bool Failed(HttpContext context) => context.Items.ContainsKey(ItemKey);
}
