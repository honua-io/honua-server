// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Worker.Gdal.Execution;

internal sealed record GdalCommandResult
{
    public required int ExitCode { get; init; }

    public string StandardOutput { get; init; } = "";

    public string StandardError { get; init; } = "";

    public bool Succeeded => ExitCode == 0;

    internal static GdalCommandResult FromProcessOutput(
        int exitCode, BoundedProcessOutputBuffer stdout, BoundedProcessOutputBuffer stderr)
    {
        if (stdout.IsTruncated)
        {
            return new GdalCommandResult
            {
                ExitCode = exitCode == 0 ? -1 : exitCode,
                StandardError = exitCode == 0
                    ? "GDAL command standard output exceeded the capture limit."
                    : stderr + "\nGDAL command standard output exceeded the capture limit."
            };
        }

        return new GdalCommandResult
        {
            ExitCode = exitCode,
            StandardOutput = stdout.ToString(),
            StandardError = stderr.ToString()
        };
    }
}

internal interface IGdalCommandRunner
{
    Task<GdalCommandResult> RunAsync(
        string tool,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken);
}
