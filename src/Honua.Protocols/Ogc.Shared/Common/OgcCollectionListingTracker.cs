// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.Ogc.Common;

// Isolates unavailable per-layer sources during collection listings: omits broken layers,
// marks partial listings no-store so caches do not pin them after recovery, and rethrows
// the first failure when every visible collection is unavailable.
internal sealed class OgcCollectionListingTracker(HttpContext context)
{
    private Exception? _firstUnavailable;

    public bool TryRecordUnavailable(Exception exception, CancellationToken cancellationToken)
    {
        if (!OgcQueryablesUtilities.IsUnavailableCollectionSource(exception, cancellationToken))
        {
            return false;
        }

        Interlocked.CompareExchange(ref _firstUnavailable, exception, null);
        return true;
    }

    public ImmutableArray<TCollection> Complete<TCollection>(IEnumerable<TCollection?> listed)
        where TCollection : class
    {
        var collections = listed.OfType<TCollection>().ToImmutableArray();
        var firstUnavailable = Volatile.Read(ref _firstUnavailable);
        if (firstUnavailable is null)
        {
            return collections;
        }

        if (collections.IsEmpty)
        {
            ExceptionDispatchInfo.Throw(firstUnavailable);
        }

        context.Response.Headers.CacheControl = "no-store";
        return collections;
    }
}
