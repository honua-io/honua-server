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
    private static async Task<int> RunPlan(string[] args)
    {
        var parsed = ParseProcessArgs(
            args,
            "honua gp plan <id> --input <file> [--param k=v ...]");

        if (parsed.OutPath is not null)
        {
            throw new GpCliUsageException("'plan' does not run the process, so --out is not supported.");
        }

        using var provider = BuildProvider();
        var catalog = provider.GetService<IProcessCatalog>()
            ?? throw new GpCliUsageException("Process catalog is unavailable.");
        var maxArtifactBytes = provider
            .GetRequiredService<IOptions<GeoprocessingExecutorOptions>>()
            .Value.MaxArtifactBytes;

        // Resolve the same inputs `run` would: merge --param then bind --input. We
        // also capture the raw decoded input size so the estimate has an anchor.
        var inputs = new Dictionary<string, string>(parsed.Params, StringComparer.Ordinal);
        var callerInputBytes = await BindFileInputAsync(parsed.ProcessId, parsed.InputPath, catalog, inputs)
            .ConfigureAwait(false);

        var plan = GpPlanner.Build(parsed.ProcessId, inputs, catalog, maxArtifactBytes, callerInputBytes);
        if (plan is null)
        {
            // Mirror `run`'s "unknown process" usage error rather than a crash.
            throw new GpCliUsageException(
                $"Process id '{parsed.ProcessId}' is not registered. Run 'honua gp list' to see available processes.");
        }

        PrintPlan(plan);

        // Exit non-zero when the plan is invalid so scripts/CI can gate a submit on
        // a clean plan; a valid plan with only size/cost warnings still exits 0.
        return plan.IsValid ? 0 : 1;
    }

    private static void PrintPlan(GpPlan plan)
    {
        Console.WriteLine($"process      : {plan.ProcessId}  ({plan.Title})");
        Console.WriteLine($"category     : {plan.Category}");
        Console.WriteLine($"runtime      : {plan.RuntimeProfile}");
        Console.WriteLine($"valid        : {(plan.IsValid ? "yes" : "NO")}");
        Console.WriteLine();

        Console.WriteLine("steps:");
        foreach (var step in plan.Steps)
        {
            var deps = step.DependsOn.Count == 0 ? "-" : string.Join(", ", step.DependsOn);
            Console.WriteLine($"  {step.StepId}  {step.ProcessId}  (depends on: {deps})");
            foreach (var param in step.Parameters)
            {
                var req = param.Required ? "required" : "optional";
                var value = param.DisplayValue ?? "(unset)";
                var src = param.Source switch
                {
                    GpParamSource.Caller => "caller",
                    GpParamSource.Default => "default",
                    _ => "unset",
                };
                Console.WriteLine($"    - {param.Name} [{param.ValueType}, {req}] = {value}  ({src})");
            }
        }
        Console.WriteLine();

        var outputs = plan.Outputs.Count == 0 ? "-" : string.Join(", ", plan.Outputs);
        Console.WriteLine($"outputs      : {outputs}");
        Console.WriteLine();

        var estimate = plan.Estimate;
        Console.WriteLine("size/cost estimate (HEURISTIC — not a guarantee):");
        Console.WriteLine($"  input bytes      : {GpPlanner.FormatBytes(estimate.InputBytes)}");
        Console.WriteLine(estimate.EstimatedOutputBytes is { } outBytes
            ? $"  est. output      : ~{GpPlanner.FormatBytes(outBytes)}"
            : "  est. output      : (not estimable offline)");
        Console.WriteLine($"  cap (MaxArtifactBytes) : {GpPlanner.FormatBytes(estimate.MaxArtifactBytes)}");
        Console.WriteLine($"  basis            : {estimate.Basis}");
        Console.WriteLine($"  resource hint    : profile={plan.RuntimeProfile}, long-running={(estimate.LongRunning ? "yes" : "no")}");
        Console.WriteLine();

        if (plan.Errors.Count > 0)
        {
            Console.WriteLine("errors (block submit):");
            foreach (var error in plan.Errors)
            {
                Console.WriteLine($"  ✗ {error}");
            }
            Console.WriteLine();
        }

        if (plan.Warnings.Count > 0)
        {
            Console.WriteLine("warnings:");
            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"  ! {warning}");
            }
            Console.WriteLine();
        }

        Console.WriteLine(plan.IsValid
            ? "Plan is valid. Submit with: honua gp run " + plan.ProcessId + " ..."
            : "Plan is INVALID — fix the errors above before submitting.");
    }

    private static ProcessArgs ParseProcessArgs(string[] args, string usage)
    {
        if (args.Length == 0)
        {
            throw new GpCliUsageException($"Missing <processId>. Usage: {usage}");
        }

        var processId = args[0];
        string? inputPath = null;
        string? outPath = null;
        string? receiptDir = null;
        var noReceipt = false;
        var glassBoxRequested = false;
        // null = auto: use the container path when the worker image is present locally,
        // else the fast in-process path. true = force container, false = force in-process.
        bool? forceContainer = null;
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--input" or "-i":
                    inputPath = NextValue(args, ref i, "--input");
                    break;
                case "--out" or "-o":
                    outPath = NextValue(args, ref i, "--out");
                    break;
                case "--receipt-dir":
                    receiptDir = NextValue(args, ref i, "--receipt-dir");
                    break;
                case "--no-receipt":
                    noReceipt = true;
                    break;
                case "--glass-box" or "--debug" or "-d":
                    glassBoxRequested = true;
                    break;
                case "--container" or "--real-worker":
                    forceContainer = true;
                    break;
                case "--in-process":
                    forceContainer = false;
                    break;
                case "--param" or "-p":
                    var kv = NextValue(args, ref i, "--param");
                    var eq = kv.IndexOf('=', StringComparison.Ordinal);
                    if (eq <= 0)
                    {
                        throw new GpCliUsageException($"Invalid --param '{kv}'; expected key=value.");
                    }

                    inputs[kv[..eq]] = kv[(eq + 1)..];
                    break;
                default:
                    throw new GpCliUsageException($"Unknown option '{args[i]}'.");
            }
        }

        return new ProcessArgs(processId, inputPath, outPath, glassBoxRequested, forceContainer, inputs, receiptDir, noReceipt);
    }

    private static async Task<long> BindFileInputAsync(
        string processId,
        string? inputPath,
        IProcessCatalog? catalog,
        Dictionary<string, string> inputs)
    {
        if (inputPath is null)
        {
            return 0;
        }

        if (!File.Exists(inputPath))
        {
            throw new GpCliUsageException($"--input file not found: {inputPath}");
        }

        var inputParameter = ResolveFileInputParameter(catalog?.GetProcess(processId));
        if (inputParameter is null)
        {
            throw new GpCliUsageException(
                $"Process '{processId}' has no file-like input to bind --input to; supply inputs with --param instead.");
        }

        var bytes = await File.ReadAllBytesAsync(inputPath).ConfigureAwait(false);
        inputs.TryAdd(inputParameter.Name, EncodeFileInput(inputParameter, bytes));

        return bytes.LongLength;
    }
}
