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
    private static async Task<int> RunPublish(string[] args)
    {
        using var provider = BuildProvider();
        var executors = ResolveExecutors(provider);
        var runner = new GeoprocessingLocalRunner(executors);
        var processIds = runner.AvailableProcessIds.ToHashSet(StringComparer.Ordinal);
        var catalog = provider.GetService<IProcessCatalog>();

        return await GpPublishCommand.RunAsync(
            args,
            processIds,
            catalog,
            CreatePublishClient,
            Console.Out,
            Console.Error).ConfigureAwait(false);
    }

    private static WorkflowPackagePublishClient CreatePublishClient(GpPublishOptions options)
    {
        var baseAddress = ParseServer(options.Server);

        // Publishing a workflow package can involve a non-trivial upload; use a generous
        // but bounded timeout rather than none (the CLI would otherwise hang indefinitely
        // on an unresponsive/unreachable --server), and never follow redirects so request
        // headers stay bound to the configured --server origin.
        var http = new HttpClient(NoRedirectHandler, disposeHandler: false)
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromMinutes(5),
        };
        return new WorkflowPackagePublishClient(http, options.ApiKey, options.BearerToken);
    }

    private static HttpClient CreateExportClient(GpExportBundleOptions options)
        => new(NoRedirectHandler, disposeHandler: false)
        {
            BaseAddress = ParseServer(options.Server),
            Timeout = TimeSpan.FromMinutes(5),
        };

    private static Uri ParseServer(string server)
        => Uri.TryCreate(server, UriKind.Absolute, out var baseAddress)
            ? baseAddress
            : throw new GpCliUsageException($"Invalid --server URL: '{server}'.");

    private static async Task InjectRegistrationAndCatalogAsync(
        string repoRoot,
        string processId,
        GpProcessKind kind)
    {
        var className = GpScaffolder.ToTypeStem(processId)
            + (kind == GpProcessKind.Gdal ? "NativeJobExecutor" : "JobExecutor");
        var registrationCall = kind == GpProcessKind.Gdal
            ? $"RegisterGdalExecutor<{className}>(services);"
            : $"Register<{className}>(services);";
        // repoRoot is an absolute directory path from ResolveRepoRoot(), and both branches
        // are compile-time literal repo-relative paths, so Path.Combine cannot silently drop
        // either segment here.
        var registrationFile = Path.Join(
            repoRoot,
            kind == GpProcessKind.Gdal
                ? "src/Honua.Worker.Gdal/GdalWorkerServiceCollectionExtensions.cs"
                : "src/Honua.Geoprocessing/Core/Features/Geoprocessing/GeoprocessingServiceCollectionExtensions.cs");

        if (File.Exists(registrationFile))
        {
            var source = await File.ReadAllTextAsync(registrationFile).ConfigureAwait(false);
            if (GpScaffoldInjector.TryInsertRegistration(source, registrationCall, out var updated, out var error))
            {
                await File.WriteAllTextAsync(registrationFile, updated).ConfigureAwait(false);
                Console.WriteLine($"  registered {className} in {Path.GetFileName(registrationFile)}");
            }
            else
            {
                Console.WriteLine($"  NOTE: could not auto-register ({error}). Add '{registrationCall}' by hand.");
            }
        }

        // The catalog lives in Honua.Geoprocessing for both kinds (it is the managed-side
        // metadata surface; native processes still declare a definition with the native
        // runtime profile). repoRoot is absolute and the second segment is a compile-time
        // literal, so Path.Combine cannot silently drop either argument here.
        var catalogFile = Path.Join(
            repoRoot,
            "src/Honua.Geoprocessing/Core/Features/Geoprocessing/BuiltInProcessCatalog.cs");
        if (File.Exists(catalogFile))
        {
            var source = await File.ReadAllTextAsync(catalogFile).ConfigureAwait(false);
            if (GpScaffoldInjector.TryInsertCatalogEntry(source, processId, kind, out var updated, out var error))
            {
                await File.WriteAllTextAsync(catalogFile, updated).ConfigureAwait(false);
                Console.WriteLine($"  catalogued {processId} in BuiltInProcessCatalog.cs");
            }
            else
            {
                Console.WriteLine($"  NOTE: could not auto-catalog ({error}). Add a ProcessDefinition by hand.");
            }
        }

        var capabilityFile = Path.Join(
            repoRoot,
            "src/Honua.Geoprocessing/Core/Features/Geoprocessing/ProcessExecutionCapabilityCatalog.cs");
        if (File.Exists(capabilityFile))
        {
            var source = await File.ReadAllTextAsync(capabilityFile).ConfigureAwait(false);
            if (GpScaffoldInjector.TryInsertJobClassification(source, processId, out var updated, out var error))
            {
                await File.WriteAllTextAsync(capabilityFile, updated).ConfigureAwait(false);
                Console.WriteLine($"  classified {processId} as a job capability");
            }
            else
            {
                Console.WriteLine($"  NOTE: could not auto-classify ({error}). Add the process id to JobProcessIds by hand.");
            }
        }
    }

    private static string? ResolveRepoRoot()
    {
        // dir.FullName is always an absolute directory path from DirectoryInfo, and "Honua.sln"
        // is a compile-time literal, so Path.Combine cannot silently drop either segment here.
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (File.Exists(Path.Join(dir.FullName, "Honua.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static string? ResolveFixtureRoot(string? explicitRoot)
    {
        if (explicitRoot is not null)
        {
            return Directory.Exists(explicitRoot) ? Path.GetFullPath(explicitRoot) : null;
        }

        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            var candidate = Path.Join(dir.FullName, GpScaffolder.FixtureRoot);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private readonly record struct ProcessArgs(
        string ProcessId,
        string? InputPath,
        string? OutPath,
        bool GlassBoxRequested,
        bool? ForceContainer,
        Dictionary<string, string> Params,
        string? ReceiptDir = null,
        bool NoReceipt = false);

    private static ProcessParameterSpec? ResolveFileInputParameter(ProcessDefinition? definition)
    {
        if (definition is null)
        {
            return null;
        }

        return definition.Parameters.FirstOrDefault(parameter => parameter.AcceptsGeoJsonDataUri)
            ?? definition.Parameters.FirstOrDefault(parameter => parameter.IsInlineDocument())
            ?? definition.Parameters.FirstOrDefault(parameter => parameter.AcceptsRasterSource)
            ?? definition.Parameters.FirstOrDefault(parameter => parameter.Required && IsFileLike(parameter));
    }

    private static bool IsFileLike(ProcessParameterSpec parameter)
        => parameter.ValueType is ProcessParameterValueType.Wkb
            or ProcessParameterValueType.WkbArray
            or ProcessParameterValueType.Text;

    private static string EncodeFileInput(ProcessParameterSpec parameter, byte[] bytes)
    {
        if (parameter.AcceptsGeoJsonDataUri)
        {
            return Execution.FeatureCollectionArtifact.DataUriPrefix + Convert.ToBase64String(bytes);
        }

        return parameter.IsInlineDocument()
            ? DecodeDocumentText(bytes)
            : Convert.ToBase64String(bytes);
    }

    private static string DecodeDocumentText(byte[] bytes)
    {
        using var reader = new StreamReader(
            new MemoryStream(bytes),
            System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string Summarize(string artifact)
    {
        if (artifact.Length <= 80)
        {
            return artifact;
        }

        return artifact[..77] + "...";
    }

    private static string NextValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new GpCliUsageException($"Option '{option}' requires a value.");
        }

        return args[++index];
    }

    private static int PrintUsageAndOk()
    {
        PrintUsage();
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine();
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("honua gp — headless geoprocessing dev runner (GP Devkit)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  Installed tool: honua-gp-devkit <command> (equivalent to the honua gp command family below)");
        Console.WriteLine("  honua gp doctor [--managed-only] [--json]  (also reports docker, kind, kubectl, and helm)");
        Console.WriteLine("  honua gp list [--json] [--probe-container] [--project <dir>]");
        Console.WriteLine("  honua gp describe <processId> [--json] [--probe-container]");
        Console.WriteLine("  honua gp describe --project <dir> [--json]");
        Console.WriteLine("  honua gp plan <processId> [--input <file>] [--param k=v ...]");
        Console.WriteLine("  honua gp run  <processId> [--input <file>] [--param k=v ...] [--out <file>] [--glass-box] [--real-worker]");
        Console.WriteLine("  honua gp test [<fixtureId>] [--root <dir>] [--update]");
        Console.WriteLine("  honua gp test --project <dir> [--update] [--harness-root <checkout>]   (custom-code project)");
        Console.WriteLine("  honua gp init --language python|dotnet --name <process> [--output <dir>] [--harness-root <checkout>]");
        Console.WriteLine("  honua gp new <id> [--kind geometry|gdal] [--output <dir>]");
        Console.WriteLine("  honua gp publish <id> [--server <url>] [--api-key <key>] [--message <m>] [--dry-run] [--publish]");
        Console.WriteLine("  honua gp release [--descriptor honua-gp.yaml] --output <dir> [--source-repository o/n] [--source-sha <sha>] [--runtime-image <ref@sha256:..>] [--json]");
        Console.WriteLine("  honua gp release verify <lock.json> [--artifacts <dir>] [--json]");
        Console.WriteLine("  honua gp export-bundle <jobId> (--metadata-only | --input-id <id> ...) [--output <file>] [--server <url>] [--api-key <key>]");
        Console.WriteLine("  honua gp reproduce <bundle.json> [--lock <lock.json>] [--checkout <dir>] [--process <id>]");
        Console.WriteLine();
        Console.WriteLine("Run options:");
        Console.WriteLine("  --input, -i <file>  Read a file and bind it (base64) to the process's primary input.");
        Console.WriteLine("  --param, -p k=v     Set a step-0 input (repeatable). Overrides --input for the same key.");
        Console.WriteLine("  --out,   -o <file>  Write the first published artifact's bytes to <file> (run only).");
        Console.WriteLine("  --root,  -r <dir>   Golden fixtures directory (default: nearest tests/fixtures/gp).");
        Console.WriteLine("  --update,-u         Regenerate goldens from the produced artifacts (also via HONUA_GP_UPDATE_GOLDENS).");
        Console.WriteLine("  --kind,  -k <k>     'geometry' (managed, default) or 'gdal' (native) scaffold for `new`.");
        Console.WriteLine("  --output,-o <dir>   Preview the scaffold under <dir> instead of writing into the checkout.");
        Console.WriteLine("  --glass-box, --debug, -d  DEV-ONLY (run): show the unsanitized native command(s),");
        Console.WriteLine("                      full stdout/stderr, scratch dirs, and a repro hint (also HONUA_GP_GLASSBOX).");
        Console.WriteLine("  HONUA_GP_WORKER_IMAGE / HONUA_GP_CONTAINER_USER / HONUA_GP_CONTAINER_RUNTIME configure native containers.");
        Console.WriteLine("  --real-worker       Run native gdal.* steps inside the real honua-worker-etl");
        Console.WriteLine("  (--container)       image (docker run) instead of the host GDAL CLIs, so the run");
        Console.WriteLine("                      crosses the same image/CRS/arg boundary a native submit does.");
        Console.WriteLine("                      Default: auto (container when the image is present, else in-process).");
        Console.WriteLine("  --in-process        Force the fast host-CLI path even when the worker image is present.");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  doctor  Report the managed probe, native image, and integration profile. Also reports");
        Console.WriteLine("          docker, kind, kubectl, and helm as found or missing, with one remediation line each.");
        Console.WriteLine("          Missing tools do not change the exit code.");
        Console.WriteLine("  describe  Show a process's typed parameters, outputs, inputs JSON Schema, and an example (--json for the machine view).");
        Console.WriteLine("            --project <dir> reports that custom project's runtime, dependency lock, and local harness (runnableHere). It never submits to a server.");
        Console.WriteLine("  plan  Dry-run: validate params + DAG and estimate output size/cost WITHOUT executing.");
        Console.WriteLine("  run   Execute the process and emit its artifact(s).");
        Console.WriteLine("  test  Run golden-file fixtures under tests/fixtures/gp (or --root) and assert outputs;");
        Console.WriteLine("        with --project (or a honua-gp.yaml in the cwd) run a custom-code project through its local harness");
        Console.WriteLine("        and compare the artifacts with expected/ (first difference + receipt path on failure).");
        Console.WriteLine("  init  Scaffold a custom-code project (Python or .NET) from the honua-samples templates:");
        Console.WriteLine("        working process, input schema, fixtures, expected artifacts, dependency lock, VS Code debugging.");
        Console.WriteLine("  --probe-container   list/describe: also check the GDAL worker image (shells out to the container runtime).");
        Console.WriteLine("  publish  Push an authored workflow to the WorkflowPackage store (GitOps approval-gated promotion).");
        Console.WriteLine("  export-bundle  Save a job's diagnostic bundle for reproduce. Input data is included only for");
        Console.WriteLine("        the inputs named with --input-id; the server records who authorized it.");
        Console.WriteLine("  reproduce  Run a diagnostic bundle locally from its exported inputs.");
        Console.WriteLine("        Does not replay production writes, reuse production paths, or move HEAD.");
        Console.WriteLine("        Exits 0 only when the local outcome matches the recorded one, including a recorded failure.");
        Console.WriteLine();
        Console.WriteLine("Publish and export-bundle options:");
        Console.WriteLine("  --server, -s <url>  Console REST server root. Default http://localhost:8080.");
        Console.WriteLine("  --api-key, -k <key> Admin API key (X-API-Key). Defaults to $HONUA_ADMIN_PASSWORD.");
        Console.WriteLine("  --bearer <token>    Bearer token instead of an API key.");
        Console.WriteLine("  --message, -m <m>   Author message stamped on the package.");
        Console.WriteLine("  --file, -f <json>   Publish an explicit WorkflowGraph JSON file.");
        Console.WriteLine("  --as-process-node   Wrap a single registered process as a one-node workflow package.");
        Console.WriteLine("  --dry-run           Validate + dry-run only; never create a publication.");
        Console.WriteLine("  --publish           Also publish the created version to a process endpoint.");
        Console.WriteLine();
        Console.WriteLine("Examples:");
        Console.WriteLine("  honua gp describe geometry.buffer          # typed params, outputs, JSON Schema, example");
        Console.WriteLine("  honua gp describe geometry.buffer --json   # machine-readable descriptor");
        Console.WriteLine("  honua gp plan geometry.buffer --param wkb=<base64> --param srid=4326 --param distance=10");
        Console.WriteLine("  honua gp run geometry.buffer --param wkb=<base64> --param srid=4326 --param distance=10");
        Console.WriteLine("  honua gp run gdal.ogr2ogr --input in.geojson --param sourceFormat=GeoJSON --param targetFormat=CSV --out out.csv");
        Console.WriteLine("  honua gp test                       # run every golden fixture under tests/fixtures/gp");
        Console.WriteLine("  honua gp test geometry-buffer-point # run one fixture by id");
        Console.WriteLine("  honua gp test --update              # regenerate goldens after an intended change");
        Console.WriteLine("  honua gp new geometry.recenter      # scaffold a registered, runnable, golden-tested process");
        Console.WriteLine("  honua gp new gdal.warp-clip --kind gdal --output /tmp/preview  # preview only");
        Console.WriteLine("  honua gp publish my-flow --file workflow.json --dry-run");
        Console.WriteLine("  honua gp publish geometry.buffer --as-process-node --publish --api-key <key>");
        Console.WriteLine("  honua gp reproduce job-diagnostic-bundle.json --lock process-release-lock.json");
    }

}

internal sealed class GpCliUsageException(string message) : Exception(message);
