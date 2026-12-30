// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Server.Hosting;
using Honua.TestKit;

namespace Honua.Server.Tests.Hosting;

// A server process expected to refuse its boot; one that is still running at the deadline is killed.
internal sealed record RefusedBootRun(bool Exited, int ExitCode, string Output)
{
    private const int TailLength = 4000;

    public string Tail => Output.Length <= TailLength ? Output : Output[^TailLength..];

    // The server reports an unhandled error itself and exits with the code of a refusal. The runtime's own text
    // appears when that report did not run.
    public static void AssertNoUnhandledError(string output)
        => output.Should().NotContain("Unhandled exception")
            .And.NotContain(ProcessErrorLog.UnhandledErrorMessage, "the entry point must handle the refusal");

    // The cached test payload's server in Production against the given database; callers add the setting under test.
    public static ProcessStartInfo ProductionServer(string connectionString, IEnumerable<string> inheritedKeysToRemove)
        => ProductionServer(inheritedKeysToRemove, new Dictionary<string, string>
        {
            ["ConnectionStrings__DefaultConnection"] = connectionString,
            ["DataSource__Provider"] = "postgis",
        });

    // The cached test payload's server in Production with inherited settings removed, so the given environment
    // alone decides the composition. Also used for boots that are expected to succeed.
    public static ProcessStartInfo ProductionServer(
        IEnumerable<string> inheritedKeysToRemove,
        IReadOnlyDictionary<string, string> environment)
    {
        var serverDirectory = AppContext.BaseDirectory;
        var serverAssembly = Path.Join(serverDirectory, "Honua.Server.dll");
        File.Exists(serverAssembly).Should().BeTrue("the cached test payload contains the server runtime ({0})", serverDirectory);
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = serverDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(serverAssembly);
        foreach (var key in inheritedKeysToRemove)
        {
            start.Environment.Remove(key);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        UseLastingLocalStorage(start);
        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        return start;
    }

    // CI points local storage at the runner's temporary directory, which Production refuses before the
    // refusal under test can surface; isolate each run under a lasting subdirectory.
    public static void UseLastingLocalStorage(ProcessStartInfo start)
        => start.Environment["FileStorage__LocalStorage__BasePath"] = Path.Join(
            AppContext.BaseDirectory,
            "honua-storage",
            Guid.NewGuid().ToString("N"));

    public static void ConfigureManagedKeys(ProcessStartInfo start)
    {
        start.Environment["Operations__SecretChannel__KeyRingProvider"] = "AwsKms";
        start.Environment["Operations__SecretChannel__AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:000000000000:key/fixture-ring";
        start.Environment["Operations__SecretChannel__AwsKmsConnectionKeyArn"] = "arn:aws:kms:us-east-1:000000000000:key/fixture-connections";
    }

    public static void ConfigureManagedKeys(ProcessStartInfo start, TestAwsKmsContainer kms)
    {
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            start.Environment.Remove(key);
        }

        foreach (var (key, value) in kms.Environment)
        {
            start.Environment[key] = value;
        }
    }

    public static async Task<RefusedBootRun> RunAsync(ProcessStartInfo start, TimeSpan deadline)
    {
        start.Environment.TryGetValue("FileStorage__LocalStorage__BasePath", out var storagePath);
        try
        {
            using var process = new Process { StartInfo = start };
            process.Start().Should().BeTrue();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(deadline);
            var exited = true;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                exited = false;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            var output = await stdoutTask.ConfigureAwait(false) + await stderrTask.ConfigureAwait(false);
            return new RefusedBootRun(exited, process.ExitCode, output);
        }
        finally
        {
            DeleteIsolatedStorage(storagePath);
        }
    }

    private static void DeleteIsolatedStorage(string? storagePath)
    {
        var storageRoot = Path.Join(AppContext.BaseDirectory, "honua-storage") + Path.DirectorySeparatorChar;
        if (string.IsNullOrEmpty(storagePath) ||
            !storagePath.StartsWith(storageRoot, StringComparison.Ordinal) ||
            !Directory.Exists(storagePath))
        {
            return;
        }

        try
        {
            Directory.Delete(storagePath, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the isolated per-run storage directory.
        }
    }
}
