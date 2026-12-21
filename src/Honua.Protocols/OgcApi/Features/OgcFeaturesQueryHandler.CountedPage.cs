// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    private readonly record struct StreamingCountRequest(IFeatureReader Reader, int LayerId, FeatureQuery Query)
    {
        public async ValueTask<(long Total, ICountedFeaturePage? Page, long? ExhaustedTotal)> ReadAsync(
            HttpResponse response, ICountedFeatureStreamReader? countedReader, CancellationToken cancellationToken)
        {
            var page = countedReader is not null
                ? await countedReader.TryOpenCountedPageAsync(LayerId, Query, cancellationToken).ConfigureAwait(false)
                : null;
            var total = page?.TotalCount ??
                await Reader.CountAsync(LayerId, Query, cancellationToken).ConfigureAwait(false);
            if (page is not null)
            {
                await AttachCountedPageAsync(response, page).ConfigureAwait(false);
            }

            // The extra row still determines next links on streams, even at the counted end.
            if (total > StreamingThreshold)
            {
                return (total, page, null);
            }

            var exhausted = total >= 0 && total <= (Query.Offset ?? 0) &&
                countedReader?.CanResolveEmptyPageFromCount(Query) == true;
            return (total, null, exhausted ? total : null);
        }
    }

    internal static async ValueTask AttachCountedPageAsync(HttpResponse response, ICountedFeaturePage page)
    {
        if (page.TotalCount <= StreamingThreshold)
        {
            // The buffered query needs its own admission, even with a pool of one.
            await page.DisposeAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            // Filters can replace a result without executing it.
            response.RegisterForDisposeAsync(page);
        }
        catch
        {
            await page.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
