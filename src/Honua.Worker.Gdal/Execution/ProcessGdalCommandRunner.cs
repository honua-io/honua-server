// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Subprocesses;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class ProcessGdalCommandRunner(
    IOptions<GdalHardeningOptions> hardening,
    IOptions<AwsS3Options> s3Options,
    IOptions<AzureBlobOptions> azureOptions,
    ILogger<ProcessGdalCommandRunner> logger,
    IConfiguration? configuration = null) : IGdalCommandRunner
{
    internal int MaxOutputChars { get; set; } = BoundedProcessOutputBuffer.DefaultMaxOutputChars;

    public async Task<GdalCommandResult> RunAsync(
        string tool,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentNullException.ThrowIfNull(arguments);
        GdalErrorSanitizer.UseConfiguredEndpoints(s3Options.Value, azureOptions.Value);

        var startInfo = new ProcessStartInfo
        {
            FileName = tool,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Harden every GDAL subprocess: skip the indirection/network drivers
        // (VRT, WMS, …) and — for a pure local-scratch invocation — neutralize the
        // remote virtual-filesystem handlers. Applied by overwriting the inherited
        // environment so a value set on the worker process cannot weaken the policy.
        var remoteInputs = GdalRemoteInputScope.Classify(arguments);
        var hardeningEnv = GdalRuntimeHardening.BuildEnvironment(
            hardening.Value,
            remoteInputs.Remote,
            s3Options.Value,
            azureOptions.Value,
            remoteInputs.S3,
            remoteInputs.Azure);
        ApplyHardenedEnvironment(
            startInfo.Environment,
            hardeningEnv,
            s3Options.Value,
            azureOptions.Value,
            configuration);

        var nativeEntry = NativeEntryQualification.Prepare(startInfo);
        Log.RunningTool(logger, tool, string.Join(' ', arguments));

        using var process = new Process { StartInfo = startInfo };
        var stdout = BoundedProcessOutputBuffer.CreateWithoutTruncationMarker(
            MaxOutputChars);
        var stderr = BoundedProcessOutputBuffer.CreateWithTruncationMarker();

        await RunCapturedProcessAsync(process,
            new ProcessCapture(nativeEntry, stdout.AppendText, stderr.AppendText), cancellationToken).ConfigureAwait(false);

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

        var result = BoundedProcessOutputBuffer.BuildCommandResult(process.ExitCode, stdout, stderr);

        Log.ToolCompleted(logger, tool, result.ExitCode);
        return result;
    }

    private sealed record ProcessCapture(
        NativeEntryQualification? NativeEntry,
        Action<string> StandardOutput,
        Action<string> StandardError);

    internal static Task RunProcessAsync(
        Process process, NativeEntryQualification? nativeEntry, CancellationToken cancellationToken)
        => RunCapturedProcessAsync(process, new ProcessCapture(nativeEntry, _ => { }, _ => { }), cancellationToken);

    private static async Task RunCapturedProcessAsync(
        Process process, ProcessCapture capture, CancellationToken cancellationToken)
    {
        var nativeEntry = capture.NativeEntry;
        SubprocessOutputCapture? output = null;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start the GDAL tool.");
            }
            output = new SubprocessOutputCapture(
                process, capture.StandardOutput, capture.StandardError);
            if (nativeEntry is not null)
            {
                await nativeEntry.WaitAsync(process, cancellationToken).ConfigureAwait(false);
            }
            await ExecutionQualificationBarrier.WaitAsync(
                "native-process-started", cancellationToken, process.Id).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            nativeEntry?.Release();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await output.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Any launch/reader/handshake/IO failure must kill a child held before main,
            // not just operator cancellation. Reap is bounded and preserves the original error.
            SubprocessEnvironmentScrubber.TryKill(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                // Independent observation still refuses a surviving/unreaped native child.
            }
            throw;
        }
        finally
        {
            if (output is not null)
            {
                await output.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static void ApplyHardenedEnvironment(
        IDictionary<string, string?> environment,
        IReadOnlyDictionary<string, string> hardeningEnvironment,
        AwsS3Options s3Options,
        AzureBlobOptions azureOptions,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(hardeningEnvironment);
        ArgumentNullException.ThrowIfNull(s3Options);
        ArgumentNullException.ThrowIfNull(azureOptions);

        var additionalSensitiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddEnvironmentReference(additionalSensitiveNames, s3Options.AccessKeyId);
        AddEnvironmentReference(additionalSensitiveNames, s3Options.SecretAccessKey);
        AddEnvironmentReference(additionalSensitiveNames, azureOptions.ConnectionString);
        if (configuration is not null)
        {
            AddEnvironmentReference(additionalSensitiveNames, configuration["FileStorage:AwsS3:AccessKeyId"]);
            AddEnvironmentReference(additionalSensitiveNames, configuration["FileStorage:AwsS3:SecretAccessKey"]);
            AddEnvironmentReference(additionalSensitiveNames, configuration["FileStorage:AzureBlob:ConnectionString"]);
        }

        // Strip inherited cloud credentials, configured secret references, and host secrets
        // before re-adding only the values BuildEnvironment authorized for this invocation.
        SubprocessEnvironmentScrubber.Scrub(environment, additionalSensitiveNames);

        foreach (var kvp in hardeningEnvironment)
        {
            environment[kvp.Key] = kvp.Value;
        }
    }

    private static void AddEnvironmentReference(HashSet<string> sensitiveNames, string? configuredValue)
    {
        const string prefix = "env:";
        if (configuredValue is not null && configuredValue.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var name = configuredValue[prefix.Length..].Trim();
            if (name.Length > 0)
            {
                sensitiveNames.Add(name);
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9200, LogLevel.Information, "Running GDAL tool {Tool} {Arguments}")]
        public static partial void RunningTool(ILogger logger, string tool, string arguments);

        [LoggerMessage(9201, LogLevel.Information, "GDAL tool {Tool} exited with code {ExitCode}")]
        public static partial void ToolCompleted(ILogger logger, string tool, int exitCode);
    }
}
