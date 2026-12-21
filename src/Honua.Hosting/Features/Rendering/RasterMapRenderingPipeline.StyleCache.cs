// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Infrastructure.Rendering;

internal static partial class RasterMapRenderingPipeline
{
    // Layer IDs can outlive their catalog entries. Bound both the number of parsed plans
    // and the source text they retain, without taking an eviction lock on every tile hit.
    internal sealed class RasterStyleCache<TStyle>(Func<TStyle, long> textLength) where TStyle : class
    {
        internal const int MaxEntries = 1024;
        internal const int MaxTextCharacters = 4 * 1024 * 1024;

        private readonly ConcurrentDictionary<int, TStyle> _entries = new();
        private readonly LinkedList<int> _admissions = new();
        private readonly Lock _gate = new();
        private long _retainedCharacters;

        internal TStyle? Find(int layerId) => _entries.TryGetValue(layerId, out var style) ? style : null;

        internal void Store(int layerId, TStyle style)
        {
            var characters = textLength(style);
            lock (_gate)
            {
                if (characters > MaxTextCharacters)
                {
                    if (_entries.TryRemove(layerId, out var obsolete))
                    {
                        _retainedCharacters -= textLength(obsolete);
                        _admissions.Remove(layerId);
                    }

                    return;
                }

                if (_entries.TryGetValue(layerId, out var previous))
                {
                    _retainedCharacters -= textLength(previous);
                }
                else
                {
                    _admissions.AddLast(layerId);
                }

                _entries[layerId] = style;
                _retainedCharacters += characters;
                Trim();
            }
        }

        private void Trim()
        {
            while (_admissions.Count > MaxEntries || _retainedCharacters > MaxTextCharacters)
            {
                var oldest = _admissions.First!.Value;
                _admissions.RemoveFirst();
                if (_entries.TryRemove(oldest, out var removed))
                {
                    _retainedCharacters -= textLength(removed);
                }
            }
        }
    }
}
