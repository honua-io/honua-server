// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.FileImport.Services;

internal sealed class BufferedTextLineReader(BoundedTextLineReader inner, List<string> prefetched)
{
    private int _index;

    public long MaxRecordBytes => inner.MaxRecordBytes;

    public int PrefetchedCount => prefetched.Count;

    public string GetPrefetched(int index) => prefetched[index];

    public void RemoveFirstPrefetched() => prefetched.RemoveAt(0);

    public async Task<string?> PeekLineAsync(int index, CancellationToken cancellationToken)
    {
        var maxRecordSizeBytes = CsvRecordSampler.GetMaxRecordSizeBytes(inner.MaxRecordBytes);
        while (prefetched.Count <= index)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await CsvRecordSampler.ReadBoundedInnerLineAsync(inner, maxRecordSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (line == null)
            {
                return null;
            }

            prefetched.Add(line);
        }

        return prefetched[index];
    }

    public Task<(string? Line, bool ExceededLimit)> ReadLineAsync(long maxBytes, CancellationToken cancellationToken)
    {
        if (_index < prefetched.Count)
        {
            var next = prefetched[_index++];
            return Encoding.UTF8.GetByteCount(next) > maxBytes
                ? Task.FromResult<(string?, bool)>((null, true))
                : Task.FromResult<(string?, bool)>((next, false));
        }

        return inner.ReadLineAsync(maxBytes, cancellationToken);
    }
}
