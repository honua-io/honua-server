// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Worker.Gdal.Execution;

internal sealed class BoundedProcessOutputBuffer
{
    public const int DefaultMaxOutputChars = 50 * 1024 * 1024;
    public const int DefaultMaxErrorChars = 64 * 1024;
    internal const int DefaultMaxChars = DefaultMaxErrorChars;
    internal const int DefaultStandardOutputMaxChars = DefaultMaxOutputChars;
    internal const string TruncationMarker = "... [output truncated]";
    public const string StdoutOverflowMessage = "GDAL command standard output exceeded the configured buffer limit.";

    private readonly object _sync = new();
    private readonly StringBuilder _builder = new();
    private readonly int _maxChars;
    private bool _truncated;
    private bool _appendTruncationMarker = true;
    private long _truncatedLineCount;

    public BoundedProcessOutputBuffer(int maxChars = DefaultMaxOutputChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        _maxChars = maxChars;
    }

    public static BoundedProcessOutputBuffer CreateWithTruncationMarker(int maxChars = DefaultMaxChars)
        => new(maxChars);

    public static BoundedProcessOutputBuffer CreateWithoutTruncationMarker(int maxChars = DefaultMaxOutputChars)
        => new(maxChars) { _appendTruncationMarker = false };

    public bool Truncated => IsTruncated;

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

    public void AppendLine(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_truncated)
            {
                _truncatedLineCount++;
                return;
            }

            var remaining = _maxChars - _builder.Length;
            if (remaining <= 0)
            {
                MarkTruncated();
                return;
            }

            AppendWithinRemaining(line, remaining);
        }
    }

    public void AppendText(string text)
    {
        lock (_sync)
        {
            if (_truncated)
            {
                return;
            }

            var take = Math.Min(text.Length, _maxChars - _builder.Length);
            _builder.Append(text.AsSpan(0, take));
            if (take < text.Length)
            {
                MarkTruncated();
            }
        }
    }

    public override string ToString()
    {
        lock (_sync)
        {
            return _builder.ToString();
        }
    }

    public static GdalCommandResult BuildCommandResult(
        int exitCode,
        BoundedProcessOutputBuffer stdout,
        BoundedProcessOutputBuffer stderr)
    {
        if (exitCode == 0 && stdout.IsTruncated)
        {
            var existingError = stderr.ToString().Trim();
            var message = string.IsNullOrEmpty(existingError)
                ? StdoutOverflowMessage
                : $"{StdoutOverflowMessage} {existingError}";
            return new GdalCommandResult
            {
                ExitCode = 1,
                StandardOutput = string.Empty,
                StandardError = message,
                StandardOutputTruncated = true,
            };
        }

        return new GdalCommandResult
        {
            ExitCode = exitCode,
            StandardOutput = stdout.ToString(),
            StandardError = stderr.ToString(),
            StandardOutputTruncated = stdout.IsTruncated,
        };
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

        MarkTruncated();
    }

    private void MarkTruncated()
    {
        _truncated = true;
        _truncatedLineCount++;
        if (_appendTruncationMarker && _maxChars >= TruncationMarker.Length)
        {
            _builder.Length = Math.Min(_builder.Length, _maxChars - TruncationMarker.Length);
            _builder.Append(TruncationMarker);
        }
    }
}
