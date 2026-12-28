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
    private static async Task<int> RunListAsync(string[] args)
    {
        string? project = null;
        var asJson = false;
        var probeContainer = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json":
                    asJson = true;
                    break;
                case "--probe-container":
                    probeContainer = true;
                    break;
                case "--project":
                    project = NextValue(args, ref i, "--project");
                    break;
                default:
                    throw new GpCliUsageException("Usage: honua-gp-devkit list [--json] [--probe-container] [--project <dir>]");
            }
        }

        using var provider = BuildProvider();
        var executors = ResolveExecutors(provider);
        var runner = new GeoprocessingLocalRunner(executors);
        var catalog = provider.GetService<IProcessCatalog>();
        var probe = await BuildProbeAsync(probeContainer).ConfigureAwait(false);
        (GpProjectManifest Manifest, GpRunnability Verdict)? projectDiscovery = project is null ? null : DiscoverProject(project);

        if (asJson)
        {
            var definitions = new JsonArray();
            foreach (var id in runner.AvailableProcessIds)
            {
                var definition = catalog?.GetProcess(id);
                var runnability = GpRunnabilityAssessor.Assess(definition, id, ExecutorProfile(executors, id), probe);
                if (definition is null)
                {
                    var bare = new JsonObject { ["id"] = id, ["dependenciesVerified"] = false };
                    runnability.WriteTo(bare);
                    definitions.Add(bare);
                }
                else
                {
                    definitions.Add(JsonNode.Parse(GpDescribeRenderer.RenderJson(definition, runnability)));
                }
            }

            if (projectDiscovery is { } discovered)
            {
                definitions.Add(GpProjectDiscovery.WriteDescriptor(discovered.Manifest, discovered.Verdict));
            }

            Console.WriteLine(definitions.ToJsonString());
            return 0;
        }

        Console.WriteLine("Available geoprocessing processes:");
        Console.WriteLine("  (registered; [mode] or [mode, blocked: <prerequisite>] says whether it can run here)");
        foreach (var id in runner.AvailableProcessIds)
        {
            var def = catalog?.GetProcess(id);
            var runnability = GpRunnabilityAssessor.Assess(def, id, ExecutorProfile(executors, id), probe);
            var verdict = runnability.RunnableHere ? runnability.ExecutionModeLabel : $"{runnability.ExecutionModeLabel}, blocked: {runnability.BlockedBy}";
            Console.WriteLine(def is not null ? $"  {id,-32} {def.Title,-48} [{verdict}]" : $"  {id,-32} {"",-48} [{verdict}]");
        }

        if (projectDiscovery is { } projectVerdict)
        {
            var label = projectVerdict.Verdict.RunnableHere
                ? projectVerdict.Verdict.ExecutionModeLabel
                : $"{projectVerdict.Verdict.ExecutionModeLabel}, blocked: {projectVerdict.Verdict.BlockedBy}";
            Console.WriteLine();
            Console.WriteLine("Custom project (local; not a catalog registration):");
            Console.WriteLine($"  {projectVerdict.Manifest.Name,-32} {projectVerdict.Manifest.Entrypoint,-48} [{label}]");
        }

        return 0;
    }

    private static string? ExecutorProfile(IEnumerable<IProcessExecutor> executors, string processId)
    {
        var executor = executors.FirstOrDefault(e => e.ProcessIds.Contains(processId, StringComparer.Ordinal));
        if (executor is null)
        {
            return null;
        }

        return executor.AcceptedRuntimeProfiles.Contains(RuntimeProfiles.Native) ? RuntimeProfiles.Native
            : executor.AcceptedRuntimeProfiles.Contains(CustomCodeJobContract.RuntimeProfile) ? CustomCodeJobContract.RuntimeProfile
            : null;
    }

    private static async Task<GpEnvironmentProbe> BuildProbeAsync(
        bool probeContainer,
        bool? knownImageAvailability = null,
        CancellationToken cancellationToken = default)
    {
        var configuration = GpContainerConfiguration.Create();
        var image = configuration["GdalContainer:Image"]!;
        if (knownImageAvailability is { } known)
        {
            return new GpEnvironmentProbe(known, image);
        }

        if (!probeContainer)
        {
            return new GpEnvironmentProbe(null, image);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        bool available;
        try
        {
            available = await GdalContainerProbe.IsImageAvailableAsync(
                image,
                configuration["GdalContainer:DockerExecutable"]!,
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            available = false;
        }

        return new GpEnvironmentProbe(available, image);
    }

    private static async Task<int> RunDoctor(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg is not ("--json" or "--managed-only"))
            {
                throw new GpCliUsageException($"Unknown option '{arg}'.");
            }
        }

        using var provider = BuildProvider();
        var runner = new GeoprocessingLocalRunner(ResolveExecutors(provider));
        // Exercise an actual executor: registration alone cannot prove local readiness.
        var probe = await runner.RunAsync("geometry.buffer", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wkb"] = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
            ["srid"] = "3857",
            ["distance"] = "10",
        }).ConfigureAwait(false);
        var configuration = GpContainerConfiguration.Create();
        var managedOnly = args.Contains("--managed-only", StringComparer.Ordinal);
        var image = configuration["GdalContainer:Image"]!;
        var nativeReady = false;
        if (!managedOnly)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                nativeReady = await GdalContainerProbe.IsImageAvailableAsync(
                    image, configuration["GdalContainer:DockerExecutable"]!, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                nativeReady = false;
            }
        }

        // Ports are the defaults published by docker/compose/docker-compose.gp-dev.yml
        // (POSTGRES_PORT, HONUA_HTTP_PORT, HONUA_GRPC_PORT).
        const string integrationProfile =
            "integration profile: Docker Compose v2; free host ports 5432 (PostGIS), 8080 (HTTP) and 8081 (gRPC); export HONUA_ADMIN_PASSWORD as a random admin API key, then run docker compose --project-directory . -f docker/compose/docker-compose.gp-dev.yml --profile integration up --build -d.";
        var report = new JsonObject
        {
            ["schemaVersion"] = "1.0",
            ["managed"] = probe.Succeeded ? "ready" : "failed",
            ["registeredProcessCount"] = runner.AvailableProcessIds.Count,
            ["nativeWorker"] = managedOnly ? "notChecked" : nativeReady ? "imageAvailable" : "unavailable",
            ["workerImage"] = image,
            ["serviceBacked"] = "requiresIntegrationStack",
            ["integrationProfile"] = integrationProfile,
            ["note"] = "Image availability is a prerequisite check; use run --real-worker to verify native execution. Service-backed processes require server/database configuration.",
        };
        GpHarnessPrerequisiteProbe.WriteJson(report);
        var toolchain = GpHarnessPrerequisiteProbe.FormatReport();
        Console.WriteLine(args.Contains("--json", StringComparer.Ordinal)
            ? report.ToJsonString()
            : $"managed: {report["managed"]}\nnative worker: {report["nativeWorker"]} ({image})\n{integrationProfile}\n{report["note"]}\n{toolchain}");
        // Toolchain presence is reported only. It is not part of this exit code.
        return probe.Succeeded && (managedOnly || nativeReady) ? 0 : 1;
    }

    private static async Task<int> RunDescribeAsync(string[] args)
    {
        if (args.Length == 0)
        {
            throw new GpCliUsageException(
                "Missing <processId>. Usage: honua gp describe <processId> [--json] [--project <dir>]");
        }

        string? processId = null;
        string? project = null;
        var asJson = false;
        var probeContainer = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" or "-j":
                    asJson = true;
                    break;
                case "--probe-container":
                    probeContainer = true;
                    break;
                case "--project":
                    project = NextValue(args, ref i, "--project");
                    break;
                default:
                    if (args[i].StartsWith('-') || processId is not null)
                    {
                        throw new GpCliUsageException($"Unknown option '{args[i]}'. Usage: honua gp describe <processId> [--json] [--project <dir>]");
                    }

                    processId = args[i];
                    break;
            }
        }

        if (project is not null)
        {
            if (processId is not null)
            {
                throw new GpCliUsageException("describe takes a process id or --project <dir>, not both.");
            }

            var discovered = DiscoverProject(project);
            Console.WriteLine(asJson
                ? GpProjectDiscovery.WriteDescriptor(discovered.Manifest, discovered.Verdict).ToJsonString()
                : GpProjectDiscovery.RenderText(discovered.Manifest, discovered.Verdict));
            return 0;
        }

        if (processId is null)
        {
            throw new GpCliUsageException(
                "Missing <processId>. Usage: honua gp describe <processId> [--json] [--project <dir>]");
        }

        // Resolve from the SAME live catalog `list`/`run`/`plan` use, so a described
        // process is exactly one the runner can invoke — id, typed params, outputs,
        // and runtime profile all come from the registered ProcessDefinition.
        using var provider = BuildProvider();
        var catalog = provider.GetService<IProcessCatalog>()
            ?? throw new GpCliUsageException("Process catalog is unavailable.");

        var definition = catalog.GetProcess(processId);
        if (definition is null)
        {
            // Mirror `run`'s unknown-process usage error rather than a crash.
            throw new GpCliUsageException(
                $"Process id '{processId}' is not registered. Run 'honua gp list' to see available processes.");
        }

        var probe = await BuildProbeAsync(probeContainer).ConfigureAwait(false);
        var runnability = GpRunnabilityAssessor.Assess(definition, processId, ExecutorProfile(ResolveExecutors(provider), processId), probe);
        Console.WriteLine(asJson
            ? GpDescribeRenderer.RenderJson(definition, runnability)
            : GpDescribeRenderer.RenderText(definition, runnability));
        return 0;
    }
}
