// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Infrastructure.Rendering;

// Accumulate wall time on the sampled request span. Read time is the caller's wait,
// including projection by the reader but excluding work hidden behind drawing.
internal readonly struct RasterRenderTrace(Activity? activity)
{
    internal const string Admission = "honua.render.admission_ms";
    internal const string RendererWait = "honua.render.renderer_wait_ms";
    internal const string Metadata = "honua.render.metadata_ms";
    internal const string Style = "honua.render.style_ms";
    internal const string Read = "honua.render.read_ms";
    internal const string Prepare = "honua.render.prepare_ms";
    internal const string Draw = "honua.render.draw_ms";
    internal const string Encode = "honua.render.encode_ms";

    private readonly Activity? _span = activity is { Recorded: true, IsAllDataRequested: true } ? activity : null;

    internal long Start() => _span is null ? 0 : Stopwatch.GetTimestamp();

    internal long Record(string phase, long start)
    {
        if (_span is null)
        {
            return 0;
        }

        var end = Stopwatch.GetTimestamp();
        Add(phase, Stopwatch.GetElapsedTime(start, end));
        return end;
    }

    // Work measured before the span started still counts towards its phase.
    internal void Add(string phase, TimeSpan elapsed)
    {
        var previous = _span?.GetTagItem(phase) is double total ? total : 0d;
        _span?.SetTag(phase, previous + elapsed.TotalMilliseconds);
    }
}
