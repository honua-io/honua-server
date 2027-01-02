// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Resilience;

namespace Honua.Infrastructure.Models;

// Remembers on the request that it failed because no database server answered, so that operations findings can tell
// an outage of the database from a fault of the one layer that was asked for.
internal static class UnreachableDatabase
{
    private const string ItemKey = "Honua.UnreachableDatabase";

    private const string WriteMayBeStoredItemKey = "Honua.WriteMayBeStored";

    // SQLSTATE class 53 covers a full disk and too many connections.
    private const string InsufficientResourcesClass = "53";

    internal static void Mark(HttpContext context) => context.Items[ItemKey] = true;

    internal static void MarkInterruptedWrite(HttpContext context)
    {
        Mark(context);
        MarkWriteMayBeStored(context);
    }

    internal static void MarkWriteMayBeStored(HttpContext context) => context.Items[WriteMayBeStoredItemKey] = true;

    internal static bool WriteMayBeStored(HttpContext context) => context.Items.ContainsKey(WriteMayBeStoredItemKey);

    // A full connection pool, a full disk or a slow answer is not an outage: the server was there.
    internal static void MarkWhenCausedBy(HttpContext context, Exception cause)
    {
        if (ExceptionMapper.IsTransientDatabaseFailure(cause)
            && !StartupDatabaseResilience.IsConnectionPoolExhausted(cause)
            && !StartupDatabaseResilience.IsDatabaseAnswerTimeout(cause)
            && !LacksResources(cause))
        {
            Mark(context);
        }
    }

    private static bool LacksResources(Exception cause)
    {
        for (var current = cause; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: { } state } && state.StartsWith(InsufficientResourcesClass, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool Failed(HttpContext context) => context.Items.ContainsKey(ItemKey);
}
