// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Io.Export;

// A streamed export commits to status 200 with its first byte, so the first row is read before any byte is
// written: a source that cannot be read then fails with a problem response instead of a truncated file.
internal static class ExportFeatureStream
{
    public static async Task<IAsyncEnumerable<Feature>> ReadFirstRowAsync(
        IAsyncEnumerable<Feature> features,
        CancellationToken cancellationToken)
    {
        var enumerator = features.GetAsyncEnumerator(cancellationToken);
        try
        {
            if (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                return ContinueFromCurrent(enumerator);
            }
        }
        catch
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await enumerator.DisposeAsync().ConfigureAwait(false);
        return AsyncEnumerable.Empty<Feature>();
    }

    private static async IAsyncEnumerable<Feature> ContinueFromCurrent(IAsyncEnumerator<Feature> enumerator)
    {
        await using (enumerator.ConfigureAwait(false))
        {
            do
            {
                yield return enumerator.Current;
            }
            while (await enumerator.MoveNextAsync().ConfigureAwait(false));
        }
    }
}
