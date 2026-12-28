// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Cli.Publish;
using Honua.Geoprocessing.Cli.Release;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.LocalRunner;
using Honua.Geoprocessing.Testing;
using Honua.Worker.Gdal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing.Cli;

public static partial class GpCli
{
    private static async Task<int> RunRun(string[] args)
    {
        var parsed = ParseProcessArgs(
            args,
            "honua gp run <id> --input <file> [--param k=v] [--out <file>] [--receipt-dir <dir> | --no-receipt]");

        // Glass-box (dev-only) is gated behind an EXPLICIT opt-in: the --glass-box/--debug
        // flag OR the HONUA_GP_GLASSBOX env truthy. Absent both, the run takes the default
        // sanitized path (no raw scratch paths / no untruncated stderr) — the same output a
        // production-equivalent caller sees.
        var glassBoxEnabled = parsed.GlassBoxRequested || IsEnvTruthy("HONUA_GP_GLASSBOX");
        var capture = glassBoxEnabled ? new GlassBoxCapture() : null;

        var gdalMode = await ResolveGdalModeAsync(parsed.ForceContainer).ConfigureAwait(false);
        using var provider = BuildProvider(gdalMode, capture);
        var executors = ResolveExecutors(provider);
        var runner = new GeoprocessingLocalRunner(executors);

        if (!runner.AvailableProcessIds.Contains(parsed.ProcessId, StringComparer.Ordinal))
        {
            throw new GpCliUsageException(
                $"Process id '{parsed.ProcessId}' is not registered. Run 'honua gp list' to see available processes.");
        }

        var inputs = new Dictionary<string, string>(parsed.Params, StringComparer.Ordinal);
        var catalog = provider.GetService<IProcessCatalog>();
        await BindFileInputAsync(parsed.ProcessId, parsed.InputPath, catalog, inputs).ConfigureAwait(false);

        // Registered is not runnable. A function whose prerequisite is missing fails here,
        // naming it; the devkit never turns a local run into a server submission.
        var runnability = GpRunnabilityAssessor.Assess(
            catalog?.GetProcess(parsed.ProcessId), parsed.ProcessId, ExecutorProfile(executors, parsed.ProcessId),
            await BuildProbeAsync(probeContainer: false, knownImageAvailability: gdalMode == GdalProcessExecutorMode.Container ? true : null).ConfigureAwait(false));
        if (!runnability.RunnableHere)
        {
            var blocker = runnability.Prerequisites.First(static p => !p.Satisfied);
            Console.Error.WriteLine($"error   : '{parsed.ProcessId}' is registered but not runnable here ({runnability.ExecutionModeLabel}).");
            Console.Error.WriteLine($"needs   : {blocker.Name} — {blocker.Detail}");
            Console.Error.WriteLine("          The devkit does not submit to a server; satisfy the prerequisite or run it in the integration stack.");
            return 1;
        }

        var result = await runner.RunAsync(parsed.ProcessId, inputs, capture).ConfigureAwait(false);
        var runnerLabel = gdalMode == GdalProcessExecutorMode.Container ? "container (honua-worker-etl image)" : "in-process";

        Console.WriteLine($"process : {result.ProcessId}");
        Console.WriteLine($"runner  : {runnerLabel}");
        Console.WriteLine($"status  : {result.Status}");
        Console.WriteLine($"elapsed : {result.Elapsed.TotalMilliseconds:F1} ms");

        if (!parsed.NoReceipt)
        {
            // The run receipt directory holds the same honua.gp.events/v1 evidence a remote
            // job leaves behind, so a local failure can be read the way a remote one is.
            var receiptPath = await WriteRunReceiptAsync(parsed.ReceiptDir ?? Path.Join(".honua", "runs"), result, runnerLabel).ConfigureAwait(false);
            Console.WriteLine($"receipt : {receiptPath}");
        }

        foreach (var command in result.Logs
            .Select(static log => log.Metadata is not null &&
                log.Metadata.TryGetValue("gdal.command", out var command)
                    ? command
                    : null)
            .OfType<string>())
        {
            // Default path prints the SANITIZED command (scratch redacted to <scratch>).
            Console.WriteLine($"command : {command}");
        }

        foreach (var warning in result.Warnings)
        {
            Console.WriteLine($"warning : {warning}");
        }

        if (result.GlassBox is not null)
        {
            PrintGlassBox(result.GlassBox);
        }

        if (!result.Succeeded)
        {
            Console.Error.WriteLine($"error   : {result.ErrorMessage}");
            return 1;
        }

        foreach (var artifact in result.Artifacts)
        {
            Console.WriteLine($"artifact: {Summarize(artifact)}");
        }

        if (parsed.OutPath is not null)
        {
            if (result.Artifacts.Count == 0)
            {
                Console.Error.WriteLine("error   : run succeeded but produced no artifact to write to --out.");
                return 1;
            }

            var executorOutputRoot = provider.GetRequiredService<IOptionsMonitor<GeoprocessingExecutorOptions>>().CurrentValue.OutputRootDirectory;
            var written = await GpRunArtifactWriter.WriteAsync(result.Artifacts[0], parsed.OutPath, executorOutputRoot).ConfigureAwait(false);
            if (written.Error is not null)
            {
                Console.Error.WriteLine($"error   : {written.Error}");
                return 1;
            }

            Console.WriteLine($"wrote   : {parsed.OutPath} ({written.BytesWritten} bytes)");
        }

        return 0;
    }

    private static async Task<string> WriteRunReceiptAsync(string receiptRoot, LocalRunResult result, string runnerLabel)
    {
        var runId = Guid.NewGuid().ToString("N");
        var runDirectory = Path.Join(Path.GetFullPath(receiptRoot), runId);
        Directory.CreateDirectory(runDirectory);

        var eventsPath = Path.Join(runDirectory, "events.jsonl");
        await using (var writer = new StreamWriter(eventsPath, append: false))
        {
            HarnessEvents.WriteDevkitRun(writer, result, result.Phases);
        }

        var receiptPath = Path.Join(runDirectory, "receipt.json");
        await using (var stream = File.Create(receiptPath))
        await using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("schemaVersion", "1.0");
            json.WriteString("runId", runId);
            json.WriteString("processId", result.ProcessId);
            json.WriteString("executionMode", "devkit");
            json.WriteString("runner", runnerLabel);
            json.WriteString("contentClassification", "local-development-unsanitized");
            json.WriteString("status", result.Succeeded ? "succeeded" : "failed");
            json.WriteNumber("exitCode", result.Succeeded ? 0 : 1);
            json.WriteNumber("elapsedMs", (long)result.Elapsed.TotalMilliseconds);
            if (result.ErrorMessage is not null)
            {
                json.WriteString("error", result.ErrorMessage);
            }

            json.WriteStartArray("artifacts");
            foreach (var artifact in result.Artifacts)
            {
                json.WriteStringValue(Summarize(artifact));
            }

            json.WriteEndArray();
            json.WriteStartArray("warnings");
            foreach (var warning in result.Warnings)
            {
                json.WriteStringValue(warning);
            }

            json.WriteEndArray();
            json.WriteString("events", "events.jsonl");
            json.WriteString("eventsSchema", HarnessEvents.Schema);
            json.WriteEndObject();
        }

        return receiptPath;
    }

    private static bool IsEnvTruthy(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return value is "1" or "true" or "TRUE" or "True" or "yes" or "on";
    }

    private static async Task<GdalProcessExecutorMode> ResolveGdalModeAsync(bool? forceContainer)
    {
        if (forceContainer == false)
        {
            return GdalProcessExecutorMode.InProcess;
        }

        var configuration = GpContainerConfiguration.Create();
        var image = configuration["GdalContainer:Image"]!;
        var imageAvailable = await GdalContainerProbe.IsImageAvailableAsync(
            image, configuration["GdalContainer:DockerExecutable"]!).ConfigureAwait(false);

        if (forceContainer == true)
        {
            if (!imageAvailable)
            {
                throw new GpCliUsageException(
                    $"--real-worker requires the '{image}' worker image, which is not " +
                    "available in the local container runtime. Build it with "
                    + "'docker build -f docker/worker-gdal/Dockerfile -t honua-worker-etl .', or drop "
                    + "--real-worker to use the fast in-process path.");
            }

            return GdalProcessExecutorMode.Container;
        }

        // Auto: prefer the real-worker fidelity path when the image is already present.
        return imageAvailable ? GdalProcessExecutorMode.Container : GdalProcessExecutorMode.InProcess;
    }

    private static void PrintGlassBox(GlassBoxReport glassBox)
    {
        Console.WriteLine();
        Console.WriteLine("──── glass box (dev) ────────────────────────────────────────");

        Console.WriteLine("timeline:");
        if (glassBox.Timeline.Count == 0)
        {
            Console.WriteLine("  (no phases reported)");
        }
        else
        {
            foreach (var phase in glassBox.Timeline)
            {
                var pct = phase.PercentComplete is { } p ? $"{p,5:F0}%" : "     ";
                Console.WriteLine($"  +{phase.Elapsed.TotalMilliseconds,7:F1} ms  {pct}  {phase.Phase}");
            }
        }

        if (glassBox.Commands.Count == 0)
        {
            Console.WriteLine("native commands: (none — managed op, no GDAL subprocess)");
        }
        else
        {
            Console.WriteLine("native commands (UNSANITIZED — real scratch paths):");
            foreach (var command in glassBox.Commands)
            {
                Console.WriteLine($"  $ {command.CommandLine}");
                Console.WriteLine($"    cwd      : {command.WorkingDirectory}");
                Console.WriteLine($"    exit     : {command.ExitCode}");
                if (!string.IsNullOrWhiteSpace(command.StandardOutput))
                {
                    Console.WriteLine("    stdout   :");
                    PrintIndented(command.StandardOutput, "      ");
                }

                if (!string.IsNullOrWhiteSpace(command.StandardError))
                {
                    Console.WriteLine("    stderr   :");
                    PrintIndented(command.StandardError, "      ");
                }
            }
        }

        if (glassBox.ScratchDirectories.Count > 0)
        {
            Console.WriteLine("scratch dirs (inspect intermediate files here):");
            foreach (var dir in glassBox.ScratchDirectories)
            {
                Console.WriteLine($"  {dir}");
            }

            Console.WriteLine("repro locally:");
            foreach (var command in glassBox.Commands)
            {
                Console.WriteLine($"  cd {command.WorkingDirectory} && {command.CommandLine}");
            }
        }

        if (glassBox.ArtifactPreviews.Count == 0)
        {
            Console.WriteLine("artifact preview: (no artifact published)");
        }
        else
        {
            Console.WriteLine("artifact preview:");
            foreach (var preview in glassBox.ArtifactPreviews)
            {
                Console.WriteLine($"  type={preview.MediaType} size={preview.SizeBytes}B");
                PrintIndented(preview.Summary, "    ");
            }
        }

        Console.WriteLine("─────────────────────────────────────────────────────────────");
    }

    private static void PrintIndented(string text, string indent)
    {
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            Console.WriteLine(indent + line);
        }
    }
}
