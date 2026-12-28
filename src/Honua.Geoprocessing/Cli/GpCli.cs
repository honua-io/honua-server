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
    // A redirect would replay the admin key to wherever it points, so the export never follows one.
    private static readonly SocketsHttpHandler NoRedirectHandler = new() { AllowAutoRedirect = false };

    public static async Task<int> RunAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        var verb = args[0];
        var rest = args[1..];

        try
        {
            return verb switch
            {
                "list" => await RunListAsync(rest).ConfigureAwait(false),
                "doctor" => await RunDoctor(rest).ConfigureAwait(false),
                "describe" => await RunDescribeAsync(rest).ConfigureAwait(false),
                "run" => await RunRun(rest).ConfigureAwait(false),
                "test" => await RunTest(rest).ConfigureAwait(false),
                "plan" => await RunPlan(rest).ConfigureAwait(false),
                "new" => await RunNew(rest).ConfigureAwait(false),
                "init" => RunInit(rest),
                "publish" => await RunPublish(rest).ConfigureAwait(false),
                "release" => GpReleaseCommand.Run(rest, Console.Out, Console.Error),
                "reproduce" => await GpReproduceCommand.RunAsync(rest, Console.Out, Console.Error).ConfigureAwait(false),
                "export-bundle" => await GpExportBundleCommand.RunAsync(
                    rest, new GpExportBundleContext(CreateExportClient, Console.Out, Console.Error)).ConfigureAwait(false),
                "-h" or "--help" or "help" => PrintUsageAndOk(),
                _ => Fail($"Unknown command '{verb}'."),
            };
        }
        catch (GpCliUsageException ex)
        {
            return Fail(ex.Message);
        }
    }

    private static ServiceProvider BuildProvider(
        GdalProcessExecutorMode gdalMode = GdalProcessExecutorMode.InProcess,
        GlassBoxCapture? glassBox = null,
        string? scratchRoot = null)
    {
        // Only the dev container settings are configurable; no job-store or control-plane
        // services are composed. Native bind mounts use the invoking developer's UID/GID.
        // reproduce passes a fresh scratch root and never a path from the bundle.
        var configuration = GpContainerConfiguration.Create(scratchRoot: scratchRoot);

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));

        // Managed geometry/analytics/transform/source/sink executors.
        services.AddGeoprocessing(configuration);
        // Native GDAL executors (options + CLI runner + executors only).
        // In container mode (--real-worker) each native gdal.* step runs inside
        // the real honua-worker-etl image so gp run/plan is a true dry-run of the
        // native submit path; the managed executor set and the durable spec are
        // unchanged — only the GDAL command runner differs.
        services.AddGdalProcessExecutors(configuration, gdalMode);

        // DEV-ONLY: when the caller opted into glass-box mode, decorate the native GDAL
        // command runner so the unsanitized command + full stdout/stderr are captured.
        // This is the ONLY place that decorator is wired; the production worker host
        // (AddGdalWorker) never installs it, so the sanitized path stays the default.
        if (glassBox is not null)
        {
            services.AddGlassBoxGdalCapture(glassBox);
        }

        return services.BuildServiceProvider();
    }

    private static List<IProcessExecutor> ResolveExecutors(ServiceProvider provider)
    {
        var all = provider.GetServices<IProcessExecutor>().ToList();
        var gdalAssembly = typeof(GdalProcessExecutorMode).Assembly;

        var managed = all.Where(e => e.GetType().Assembly != gdalAssembly).ToList();
        var claimed = new HashSet<string>(
            managed.SelectMany(e => e.ProcessIds), StringComparer.Ordinal);

        var resolved = new List<IProcessExecutor>(managed);
        foreach (var executor in all.Where(e => e.GetType().Assembly == gdalAssembly))
        {
            if (executor.ProcessIds.All(claimed.Contains))
            {
                // Pure managed/native overlap (e.g. transform.reproject): managed already owns it.
                continue;
            }

            resolved.Add(executor);
        }

        return resolved;
    }

    internal static async Task<LocalRunResult> ExecuteLocalAsync(
        string processId,
        IReadOnlyDictionary<string, string> inputs,
        string scratchRoot,
        CancellationToken cancellationToken)
    {
        using var provider = BuildProvider(GdalProcessExecutorMode.InProcess, scratchRoot: scratchRoot);
        var executors = ResolveExecutors(provider);
        var runner = new GeoprocessingLocalRunner(executors);
        if (!runner.AvailableProcessIds.Contains(processId, StringComparer.Ordinal))
        {
            return LocalRunResult.UnknownProcess(processId, string.Join(", ", runner.AvailableProcessIds));
        }

        return await runner.RunAsync(processId, inputs, cancellationToken).ConfigureAwait(false);
    }

}
