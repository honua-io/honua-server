// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Hosting.MigrateOnly;

namespace Honua.CloudIntegration.Tests;

public sealed partial class LocalSubstrateMigrateOnlyTests
{
    private static async Task<ServerRun> RunServerProcessAsync(
        string connectionString, IReadOnlyDictionary<string, string>? custodyEnvironment = null)
    {
        using var process = new Process { StartInfo = CreateServerProcessStart(connectionString, custodyEnvironment) };
        process.Start().Should().BeTrue();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The migrate-only process did not exit: " + await stderrTask);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Should().ContainSingle("standard output carries only the summary. stdout:{0}{1}{0}stderr:{0}{2}",
            Environment.NewLine, stdout, stderr.Length <= 4000 ? stderr : stderr[^4000..]);
        using var document = JsonDocument.Parse(lines[0]);
        return new ServerRun(process.ExitCode, document.RootElement.Clone(), stderr);
    }

    private static ProcessStartInfo CreateServerProcessStart(
        string connectionString, IReadOnlyDictionary<string, string>? custodyEnvironment)
    {
        var serverDirectory = AppContext.BaseDirectory;
        var serverAssembly = Path.Join(serverDirectory, "Honua.Server.dll");
        File.Exists(serverAssembly).Should().BeTrue("the test output carries the server runtime ({0})", serverDirectory);

        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = serverDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(serverAssembly);
        foreach (var key in start.Environment.Keys.Where(IsInheritedHonuaSetting).ToArray())
        {
            start.Environment.Remove(key);
        }

        // The Production migration process requires custody independently of the serving configuration.
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment[MigrateOnlyMode.SwitchKey] = "true";
        start.Environment["ConnectionStrings__DefaultConnection"] = connectionString;
        if (custodyEnvironment is not null)
        {
            foreach (var (name, value) in custodyEnvironment)
            {
                start.Environment[name] = value;
            }
        }

        return start;
    }

    private static bool IsInheritedHonuaSetting(string key)
        => key.StartsWith("HONUA_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Database__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("DataSource__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Operations__SecretChannel__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Operations:SecretChannel:", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase);

    private sealed record ServerRun(int ExitCode, JsonElement Summary, string StandardError)
    {
        public string Describe()
            => $"summary: {Summary}{Environment.NewLine}stderr tail: {(StandardError.Length <= 4000 ? StandardError : StandardError[^4000..])}";
    }
}
