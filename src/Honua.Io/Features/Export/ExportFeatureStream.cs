// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Io.Export;

// A streamed export commits to status 200 with its first byte, so the first row is read before any byte is
// written: a source that cannot be read then fails with a problem response instead of a truncated file.
// The open source reader belongs to the returned stream, which releases it when disposed even if the export
// fails before reading the rest.
internal sealed class ExportFeatureStream : IAsyncEnumerable<Feature>, IAsyncDisposable
{
    private readonly IAsyncEnumerator<Feature> _source;
    private bool _hasFirstRow;
    private bool _disposed;

    private ExportFeatureStream(IAsyncEnumerator<Feature> source) => _source = source;

    public static async Task<ExportFeatureStream> ReadFirstRowAsync(
        IAsyncEnumerable<Feature> features,
        CancellationToken cancellationToken)
    {
        var stream = new ExportFeatureStream(features.GetAsyncEnumerator(cancellationToken));
        try
        {
            stream._hasFirstRow = await stream._source.MoveNextAsync().ConfigureAwait(false);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async IAsyncEnumerator<Feature> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (!_hasFirstRow)
        {
            yield break;
        }

        do
        {
            yield return _source.Current;
        }
        while (await _source.MoveNextAsync().ConfigureAwait(false));
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            await _source.DisposeAsync().ConfigureAwait(false);
        }
    }
}
