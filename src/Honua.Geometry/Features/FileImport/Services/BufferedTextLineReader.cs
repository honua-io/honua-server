// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Core.Features.FileImport.Services;

internal sealed class BufferedTextLineReader(BoundedTextLineReader inner, List<string> prefetched)
{
    private readonly List<string?> _prefetched = [.. prefetched];
    private long _prefetchedBytes = prefetched.Sum(line => (long)Encoding.UTF8.GetByteCount(line));
    private int _index;

    public long MaxRecordBytes => inner.MaxRecordBytes;

    public int PrefetchedCount => _prefetched.Count - _index;

    public string GetPrefetched(int index) => _prefetched[_index + index]!;

    public void RemoveFirstPrefetched()
    {
        if (_index >= _prefetched.Count)
        {
            return;
        }

        ReleaseEntry(_index++);
    }

    public async Task<string?> PeekLineAsync(int index, CancellationToken cancellationToken)
    {
        var absoluteIndex = _index + index;
        var maxRecordSizeBytes = CsvRecordSampler.GetMaxRecordSizeBytes(inner.MaxRecordBytes);
        var maxPrefetchedBytes = CsvRecordSampler.GetMaxPrefetchedBytes(inner.MaxRecordBytes);
        while (_prefetched.Count <= absoluteIndex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await CsvRecordSampler.ReadBoundedInnerLineAsync(inner, maxRecordSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (line == null)
            {
                return null;
            }

            var lineBytes = (long)Encoding.UTF8.GetByteCount(line);
            if (_prefetchedBytes + lineBytes > maxPrefetchedBytes)
            {
                throw CsvRecordSampler.CreatePrefetchSizeLimitException(maxPrefetchedBytes);
            }

            _prefetched.Add(line);
            _prefetchedBytes += lineBytes;
        }

        return _prefetched[absoluteIndex];
    }

    public Task<(string? Line, bool ExceededLimit)> ReadLineAsync(long maxBytes, CancellationToken cancellationToken)
    {
        if (_index < _prefetched.Count)
        {
            var next = _prefetched[_index];
            ReleaseEntry(_index++);
            if (next is null)
            {
                return inner.ReadLineAsync(maxBytes, cancellationToken);
            }

            return Encoding.UTF8.GetByteCount(next) > maxBytes
                ? Task.FromResult<(string?, bool)>((null, true))
                : Task.FromResult<(string?, bool)>((next, false));
        }

        return inner.ReadLineAsync(maxBytes, cancellationToken);
    }

    private void ReleaseEntry(int index)
    {
        if (_prefetched[index] is { } line)
        {
            _prefetchedBytes -= Encoding.UTF8.GetByteCount(line);
            _prefetched[index] = null;
        }
    }
}
