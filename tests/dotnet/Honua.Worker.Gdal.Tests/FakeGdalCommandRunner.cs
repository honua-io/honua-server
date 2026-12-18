// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Worker.Gdal.Execution;

namespace Honua.Worker.Gdal.Tests;

internal sealed class FakeGdalCommandRunner : IGdalCommandRunner
{
    private readonly Func<string, IReadOnlyList<string>, string, GdalCommandResult> _behavior;

    public FakeGdalCommandRunner(Func<string, IReadOnlyList<string>, string, GdalCommandResult> behavior)
    {
        _behavior = behavior;
    }

    public List<(string Tool, IReadOnlyList<string> Arguments)> Invocations { get; } = [];

    public Task<GdalCommandResult> RunAsync(
        string tool,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        Invocations.Add((tool, arguments));
        return Task.FromResult(_behavior(tool, arguments, workingDirectory));
    }

    internal const string DefaultGdalInfoJson =
        """{"driverShortName":"GTiff","size":[16,16],"bands":[{"band":1,"type":"Byte","block":[16,16]}]}""";

    public static FakeGdalCommandRunner Succeeding(byte[] outputBytes, int outputArgIndexFromEnd = 0)
        => new((tool, args, _) =>
        {
            if (string.Equals(tool, "gdalinfo", StringComparison.Ordinal))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = DefaultGdalInfoJson };
            }

            var outputPath = args[^(outputArgIndexFromEnd + 1)];
            File.WriteAllBytes(outputPath, outputBytes);
            return new GdalCommandResult { ExitCode = 0 };
        });

    public static FakeGdalCommandRunner Failing(int exitCode, string stderr)
        => new((_, _, _) => new GdalCommandResult { ExitCode = exitCode, StandardError = stderr });

    public static FakeGdalCommandRunner FailingAfterProbe(int exitCode, string stderr)
        => new((tool, _, _) => string.Equals(tool, "gdalinfo", StringComparison.Ordinal)
            ? new GdalCommandResult { ExitCode = 0, StandardOutput = DefaultGdalInfoJson }
            : new GdalCommandResult { ExitCode = exitCode, StandardError = stderr });
}
