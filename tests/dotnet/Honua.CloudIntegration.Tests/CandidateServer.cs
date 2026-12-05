// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xunit.Abstractions;

namespace Honua.CloudIntegration.Tests;

internal sealed record CandidateImageIdentity
{
    public required string Reference { get; init; }

    public required string Id { get; init; }

    public required IReadOnlyList<string> RepoDigests { get; init; }

    public required string Revision { get; init; }

    public required string Compilation { get; init; }
}

internal sealed record CandidateContainerNames(string Network, string Server, string Postgres)
{
    public static CandidateContainerNames Create()
    {
        var network = $"honua-mk-{Guid.NewGuid().ToString("N")[..8]}";
        return new CandidateContainerNames(network, $"{network}-server", $"{network}-pg");
    }
}

internal sealed class CandidateServer : IAsyncDisposable
{
    internal const string BootstrapPassword = "Managed-Key-4571!bootstrap";
    internal const string Environment = "Production";

    // Production refuses to start without operation key-ring protection; a per-run random secret stands in for a
    // mounted certificate. It is passed only as a container argument and never logged.
    internal static readonly string KeyRingSecretSetting = "Operations__SecretChannel__KeyRingSecret=" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    // The key lifecycle steps send revoked and rotated-out secrets on purpose, far past the default ten failures.
    private const string DeniedRequestsAllowedBeforeLockout = "Authentication__FailedAttempts__Threshold=10000";

    private const string PostgresImage = "postgis/postgis:18-3.6";
    internal const string DatabasePassword = "managed-key-4571";

    private readonly CandidateContainerNames _names;
    private readonly int _port;

    private CandidateServer(CandidateContainerNames names, int port)
    {
        _names = names;
        _port = port;
        BaseUrl = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    public string BaseUrl { get; }

    public string DatabaseHost => _names.Postgres;

    public static async Task<CandidateServer> StartAsync(CandidateImageIdentity image, ITestOutputHelper output)
    {
        var server = new CandidateServer(CandidateContainerNames.Create(), LoopbackTcpPort.GetFree());
        try
        {
            await Docker.RunCheckedAsync(["network", "create", server._names.Network]);
            await Docker.RunCheckedAsync(server.PostgresRunArguments());
            await WaitForPostgresAsync(server._names.Postgres);
            await Docker.RunCheckedAsync(server.ServerRunArguments(image));
            await server.WaitForReadyAsync();
            output.WriteLine($"Candidate {image.Reference} ({image.Id}, revision {image.Revision}) ready at {server.BaseUrl}.");
            return server;
        }
        catch
        {
            output.WriteLine(await server.LogsAsync());
            await server.DisposeAsync();
            throw;
        }
    }

    public async Task RestartAsync()
    {
        await Docker.RunCheckedAsync(["restart", _names.Server]);
        await WaitForReadyAsync();
    }

    public async Task<int> CountLogOccurrencesAsync(string text)
    {
        var logs = await LogsAsync();
        var count = 0;
        for (var index = logs.IndexOf(text, StringComparison.Ordinal); index >= 0; index = logs.IndexOf(text, index + text.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    public async ValueTask DisposeAsync()
    {
        await Docker.RunAsync(["rm", "-f", _names.Server, _names.Postgres]);
        await Docker.RunAsync(["network", "rm", _names.Network]);
    }

    // The settings every Production candidate needs to start and answer on loopback.
    internal static string[] ProductionSettings(string connectionString, string adminPassword) =>
    [
        "-e", $"ASPNETCORE_ENVIRONMENT={Environment}",
        "-e", $"ConnectionStrings__DefaultConnection={connectionString}",
        "-e", $"HONUA_ADMIN_PASSWORD={adminPassword}",
        "-e", KeyRingSecretSetting,
        "-e", "HostValidation__AllowedHosts__0=127.0.0.1",
        "-e", "HostValidation__AllowedHosts__1=localhost",
    ];

    private string[] PostgresRunArguments() =>
    [
        "run", "-d", "--name", _names.Postgres, "--network", _names.Network,
        "-e", "POSTGRES_USER=honua", "-e", $"POSTGRES_PASSWORD={DatabasePassword}", "-e", "POSTGRES_DB=honua",
        PostgresImage
    ];

    private string[] ServerRunArguments(CandidateImageIdentity image) =>
    [
        "run", "-d", "--name", _names.Server, "--network", _names.Network,
        "-p", $"127.0.0.1:{_port.ToString(CultureInfo.InvariantCulture)}:8080",
        .. ProductionSettings($"Host={_names.Postgres};Database=honua;Username=honua;Password={DatabasePassword}", BootstrapPassword),
        "-e", DeniedRequestsAllowedBeforeLockout,
        "-e", "Security__ConnectionEncryption__MasterKey=managed-key-4571-master-key-0123456789abcdef",
        "-e", "Security__ConnectionEncryption__Salt=bWFuYWdlZC1rZXktNDU3MS1zYWx0",
        image.Reference
    ];

    // A failed `docker logs` must fail the caller: an empty or error-only log would hide what it is searched for.
    private async Task<string> LogsAsync()
    {
        var (exitCode, stdout, stderr) = await Docker.RunAsync(["logs", _names.Server]);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"docker logs {_names.Server} failed (exit {exitCode.ToString(CultureInfo.InvariantCulture)}): {stderr.Trim()}");
        }

        return stdout + stderr;
    }

    private async Task WaitForReadyAsync()
    {
        using var client = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var response = await client.GetAsync("/healthz/ready");
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Still starting.
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new TimeoutException($"Candidate server '{_names.Server}' did not become ready: {await LogsAsync()}");
    }

    private static async Task WaitForPostgresAsync(string name)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            // The image answers pg_isready during its init phase; wait for the final server too.
            var (_, logs, logErrors) = await Docker.RunAsync(["logs", name]);
            var initialized = (logs + logErrors).Contains("PostgreSQL init process complete", StringComparison.Ordinal);
            if (initialized && (await Docker.RunAsync(["exec", name, "pg_isready", "-h", "127.0.0.1", "-U", "honua", "-d", "honua"])).ExitCode == 0)
            {
                // Schema floors need both extensions before the first boot migrates.
                await Docker.RunCheckedAsync(
                [
                    "exec", name, "psql", "-U", "honua", "-d", "honua", "-v", "ON_ERROR_STOP=1",
                    "-c", "CREATE EXTENSION IF NOT EXISTS postgis", "-c", "CREATE EXTENSION IF NOT EXISTS postgis_raster"
                ]);
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new InvalidOperationException($"PostGIS container '{name}' did not become ready.");
    }
}

internal static class Docker
{
    public static async Task<bool> IsAvailableAsync()
        => (await RunAsync(["version", "--format", "{{.Server.Version}}"])).ExitCode == 0;

    public static async Task<CandidateImageIdentity> ResolveImageAsync(string reference)
    {
        var (exitCode, stdout, stderr) = await RunAsync(["image", "inspect", reference]);
        if (exitCode != 0)
        {
            await RunCheckedAsync(["pull", "-q", reference]);
            (exitCode, stdout, stderr) = await RunAsync(["image", "inspect", reference]);
        }

        exitCode.Should().Be(0, $"image '{reference}' must resolve to an immutable id: {stderr.Trim()}");
        using var inspection = JsonDocument.Parse(stdout);
        var image = inspection.RootElement[0];
        return new CandidateImageIdentity
        {
            Reference = reference,
            Id = image.GetProperty("Id").GetString()!,
            RepoDigests = StringArray(image, "RepoDigests"),
            Revision = ImageLabel(image, "org.opencontainers.image.revision"),
            Compilation = ImageLabel(image, "honua.runtime.compilation"),
        };
    }

    private static string[] StringArray(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var values) && values.ValueKind == JsonValueKind.Array
            ? [.. values.EnumerateArray().Select(value => value.GetString()!)]
            : [];

    private static string ImageLabel(JsonElement image, string labelName)
        => image.TryGetProperty("Config", out var config)
           && config.ValueKind == JsonValueKind.Object
           && config.TryGetProperty("Labels", out var labels)
           && labels.ValueKind == JsonValueKind.Object
           && labels.TryGetProperty(labelName, out var label)
            ? label.GetString() ?? string.Empty
            : string.Empty;

    public static async Task<int> MappedHostPortAsync(string containerName, int containerPort)
    {
        var (exitCode, stdout, stderr) = await RunAsync(["port", containerName, containerPort.ToString(CultureInfo.InvariantCulture)]);
        exitCode.Should().Be(0, $"container '{containerName}' must publish port {containerPort.ToString(CultureInfo.InvariantCulture)}: {stderr}");
        var mapping = stdout.Trim().Split('\n')[0];
        return int.Parse(mapping[(mapping.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
    }

    public static async Task RunCheckedAsync(IReadOnlyList<string> arguments)
    {
        var (exitCode, _, stderr) = await RunAsync(arguments);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"docker {arguments[0]} failed (exit {exitCode.ToString(CultureInfo.InvariantCulture)}): {stderr.Trim()}");
        }
    }

    public static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunAsync(IReadOnlyList<string> arguments)
    {
        using var process = new Process { StartInfo = StartInfoFor(arguments) };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => AppendLine(stdout, e.Data);
        process.ErrorDataReceived += (_, e) => AppendLine(stderr, e.Data);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static ProcessStartInfo StartInfoFor(IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static void AppendLine(StringBuilder buffer, string? line)
    {
        if (line is not null)
        {
            buffer.AppendLine(line);
        }
    }
}
