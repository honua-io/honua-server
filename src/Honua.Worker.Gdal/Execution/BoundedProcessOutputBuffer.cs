// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Worker.Gdal.Execution;

internal sealed class BoundedProcessOutputBuffer
{
    public const int DefaultMaxOutputChars = 4 * 1024 * 1024;
    public const int DefaultMaxErrorChars = 64 * 1024;

    private readonly object _sync = new();
    private readonly StringBuilder _builder = new();
    private readonly int _maxChars;
    private bool _truncated;
    private long _truncatedLineCount;

    public BoundedProcessOutputBuffer(int maxChars = DefaultMaxOutputChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        _maxChars = maxChars;
    }

    public int MaxChars => _maxChars;

    public int Length
    {
        get
        {
            lock (_sync)
            {
                return _builder.Length;
            }
        }
    }

    public bool IsTruncated
    {
        get
        {
            lock (_sync)
            {
                return _truncated;
            }
        }
    }

    public long TruncatedLineCount
    {
        get
        {
            lock (_sync)
            {
                return _truncatedLineCount;
            }
        }
    }

    public async Task CaptureAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        using var ownedReader = reader;
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            lock (_sync)
            {
                var take = Math.Min(count, _maxChars - _builder.Length);
                _builder.Append(buffer.AsSpan(0, take));
                _truncated |= take < count;
            }
        }
    }

    public void AppendLine(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_sync)
        {
            var remaining = _maxChars - _builder.Length;
            if (remaining <= 0)
            {
                _truncated = true;
                _truncatedLineCount++;
                return;
            }

            AppendWithinRemaining(line, remaining);
        }
    }

    public override string ToString()
    {
        lock (_sync)
        {
            return _builder.ToString();
        }
    }

    private void AppendWithinRemaining(string line, int remaining)
    {
        var newline = Environment.NewLine;
        var needed = (long)line.Length + newline.Length;
        if (needed <= remaining)
        {
            _builder.Append(line);
            _builder.Append(newline);
            return;
        }

        var take = Math.Min(line.Length, remaining);
        if (take > 0)
        {
            _builder.Append(line.AsSpan(0, take));
        }

        _truncated = true;
        _truncatedLineCount++;
    }
}
