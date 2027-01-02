// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Hosting.KeyRingReset;
using Honua.Server.Hosting.MigrateOnly;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Hosting;

[Protocol(TestProtocols.Infrastructure)]
public sealed class OneOffCommandProcessTests
{
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2";

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task MigrateOnly_WithoutConnectionString_ExitsWithTypedCodeAndNeverListens()
    {
        var run = await RunMigrateOnlyAsync(connectionString: null);

        run.ExitCode.Should().Be(MigrateOnlyOutcome.InvalidConfiguration.ExitCode, run.Describe());
        run.Summary.GetProperty("code").GetString().Should().Be("invalid-configuration");
        run.Summary.GetProperty("message").GetString().Should().Contain("ConnectionStrings:DefaultConnection");
        run.StandardError.Should().NotContain("Now listening on:", "migrate-only mode never starts Kestrel");
        RefusedBootRun.AssertNoUnhandledError(run.StandardError);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task MigrateOnly_WithUnreachableDatabase_ExitsDatabaseUnavailable()
    {
        var run = await RunMigrateOnlyAsync(UnreachableDatabase);

        run.ExitCode.Should().Be(MigrateOnlyOutcome.DatabaseUnavailable.ExitCode, run.Describe());
        run.Summary.GetProperty("code").GetString().Should().Be("database-unavailable");
        run.Summary.GetProperty("message").GetString().Should().NotContain("Password", "the summary never echoes the connection string");
        run.StandardError.Should().NotContain("Now listening on:");
        LogMessages(run).Should().Contain(static message => message.StartsWith("Migrate-only", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task KeyRingReset_WithUnreachableDatabase_WritesOnlyJsonLines()
    {
        var run = await RunServerAsync(new()
        {
            ["DOTNET_ENVIRONMENT"] = "Test",
            [KeyRingResetMode.SwitchKey] = "true",
            [KeyRingResetMode.ConfirmKey] = KeyRingResetMode.ExpectedConfirmation,
            ["ConnectionStrings__DefaultConnection"] = UnreachableDatabase
        });

        run.ExitCode.Should().Be(KeyRingResetOutcome.Failed.ExitCode, run.Describe());
        LogMessages(run).Should().Contain(static message => message.Contains("reset", StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> LogMessages(ServerRun run)
        => run.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => JsonSerializer.Deserialize<JsonElement>(line))
            .Select(static entry => entry.GetProperty("@mt").GetString()!)
            .ToList();

    private static Task<ServerRun> RunMigrateOnlyAsync(string? connectionString)
    {
        var settings = new Dictionary<string, string>
        {
            [MigrateOnlyMode.SwitchKey] = "true",
            ["Database__StartupResilience__DatabaseStartingWait"] = "00:00:01"
        };
        if (connectionString != null)
        {
            settings["ConnectionStrings__DefaultConnection"] = connectionString;
        }

        return RunServerAsync(settings);
    }

    private static async Task<ServerRun> RunServerAsync(Dictionary<string, string> settings)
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

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        foreach (var (key, value) in settings)
        {
            start.Environment[key] = value;
        }

        using var process = new Process { StartInfo = start };
        process.Start().Should().BeTrue();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The process did not exit: " + await stderrTask);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Should().ContainSingle("standard output carries only the summary. stdout:{0}{1}{0}stderr:{0}{2}",
            Environment.NewLine, stdout, stderr);
        using var document = JsonDocument.Parse(lines[0]);
        return new ServerRun(process.ExitCode, document.RootElement.Clone(), stderr);
    }

    // Inherited test-runner configuration (connection strings, Redis, skip/approval switches) must
    // not reach the child; it runs with only what each case sets.
    private static bool IsInheritedHonuaSetting(string key)
        => key.StartsWith("HONUA_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Database__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("DataSource__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("AWS_LAMBDA_", StringComparison.OrdinalIgnoreCase);

    private sealed record ServerRun(int ExitCode, JsonElement Summary, string StandardError)
    {
        public string Describe() => $"summary: {Summary}{Environment.NewLine}stderr tail: {Tail(StandardError)}";

        private static string Tail(string value) => value.Length <= 4000 ? value : value[^4000..];
    }
}
