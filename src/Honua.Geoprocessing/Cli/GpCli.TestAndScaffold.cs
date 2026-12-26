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
    private static async Task<int> RunTest(string[] args)
    {
        string? root = null;
        string? onlyId = null;
        string? project = null;
        string? harnessRoot = null;
        var update = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" or "-r":
                    root = NextValue(args, ref i, "--root");
                    break;
                case "--project":
                    project = NextValue(args, ref i, "--project");
                    break;
                case "--harness-root":
                    harnessRoot = NextValue(args, ref i, "--harness-root");
                    break;
                case "--update" or "-u":
                    update = true;
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new GpCliUsageException($"Unknown option '{args[i]}'.");
                    }

                    if (onlyId is not null)
                    {
                        throw new GpCliUsageException("Specify at most one fixture id.");
                    }

                    onlyId = args[i];
                    break;
            }
        }

        // A custom-code project (honua-gp.yaml) is tested through its own local harness, not
        // the in-checkout executor fixtures.
        var projectDirectory = project ?? (File.Exists(Path.Join(Directory.GetCurrentDirectory(), GpProjectManifest.FileName)) ? Directory.GetCurrentDirectory() : null);
        if (projectDirectory is not null)
        {
            if (onlyId is not null || root is not null)
            {
                throw new GpCliUsageException("A custom-code project test takes --project [--update] [--harness-root <checkout>], not a fixture id or --root.");
            }

            return await RunProjectTestAsync(projectDirectory, harnessRoot, update).ConfigureAwait(false);
        }

        var fixtureRoot = ResolveFixtureRoot(root);
        if (fixtureRoot is null)
        {
            throw new GpCliUsageException(
                "Could not locate a GP fixtures directory. Pass --root <dir> (e.g. --root tests/fixtures/gp).");
        }

        IReadOnlyList<GoldenFixture> fixtures;
        try
        {
            fixtures = GoldenFixtureLoader.Discover(fixtureRoot);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error   : failed to load fixtures from {fixtureRoot}: {ex.Message}");
            return 1;
        }

        if (onlyId is not null)
        {
            fixtures = fixtures.Where(f => string.Equals(f.Id, onlyId, StringComparison.Ordinal)).ToArray();
            if (fixtures.Count == 0)
            {
                throw new GpCliUsageException($"No GP fixture with id '{onlyId}' under {fixtureRoot}.");
            }
        }

        // Update mode is opt-in here too: --update sets the same env var the SDK reads, so
        // a normal `gp test` can never silently overwrite a golden.
        var updateMode = update || GpGoldenAssert.UpdateModeEnabled
            ? GoldenUpdateMode.Update
            : GoldenUpdateMode.Assert;

        using var provider = BuildProvider();
        var executors = ResolveExecutors(provider);
        var runner = new GpProcessTestRunner(executors);

        Console.WriteLine($"GP golden tests : {fixtures.Count} fixture(s) under {fixtureRoot}");
        Console.WriteLine($"mode            : {(updateMode == GoldenUpdateMode.Update ? "UPDATE (regenerating goldens)" : "assert")}");
        Console.WriteLine();

        var passed = 0;
        var failed = 0;
        foreach (var fixture in fixtures)
        {
            var result = await runner.RunAsync(fixture, updateMode).ConfigureAwait(false);
            if (result.Passed)
            {
                passed++;
                Console.WriteLine($"PASS  {fixture.Id,-28} {fixture.ProcessId,-18} {result.Reason}");
            }
            else
            {
                failed++;
                Console.WriteLine($"FAIL  {fixture.Id,-28} {fixture.ProcessId,-18} {result.Reason}");
                foreach (var line in (result.Comparison?.Format() ?? result.FormatFailure())
                             .Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    Console.WriteLine($"      {line.TrimEnd()}");
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"summary : {passed} passed, {failed} failed, {fixtures.Count} total");
        return failed == 0 ? 0 : 1;
    }

    private static async Task<int> RunProjectTestAsync(string projectDirectory, string? explicitHarnessRoot, bool update)
    {
        var manifestPath = Path.Join(Path.GetFullPath(projectDirectory), GpProjectManifest.FileName);
        if (!File.Exists(manifestPath))
        {
            throw new GpCliUsageException($"{projectDirectory} holds no {GpProjectManifest.FileName}; run `honua-gp-devkit init` first or pass --project <dir>.");
        }

        GpProjectManifest manifest;
        try
        {
            manifest = GpProjectManifest.Load(manifestPath);
        }
        catch (InvalidDataException ex)
        {
            throw new GpCliUsageException(ex.Message);
        }

        var projectRoot = Path.GetFullPath(projectDirectory);
        var harnessRoot = GpCustomProjectScaffolder.ResolveHarnessRoot(
            explicitHarnessRoot ?? manifest.HarnessRoot,
            projectRoot,
            manifest.ToolchainVersion);
        var verdict = GpProjectDiscovery.Assess(manifest, projectRoot, new GpEnvironmentProbe(), harnessRoot, allowInstalledRestore: true);
        if (!verdict.RunnableHere)
        {
            // Fail before restoring a toolchain or starting a harness. The named prerequisite
            // is the whole answer; this command never submits the project to a server.
            Console.Error.WriteLine($"error   : {GpProjectDiscovery.BlockedError(manifest, verdict)}");
            Console.WriteLine("summary : FAILED");
            return 1;
        }

        if (harnessRoot is null)
        {
            try
            {
                harnessRoot = GpBundledToolchain.Restore(projectDirectory, manifest.ToolchainVersion);
            }
            catch (InvalidDataException ex)
            {
                throw new GpCliUsageException(ex.Message);
            }
        }

        return await FinishProjectTestAsync(manifest, projectRoot, harnessRoot, update).ConfigureAwait(false);
    }

    private static (GpProjectManifest Manifest, GpRunnability Verdict) DiscoverProject(string projectDirectory)
    {
        var root = Path.GetFullPath(projectDirectory);
        if (!Directory.Exists(root))
        {
            throw new GpCliUsageException($"Project directory '{projectDirectory}' does not exist.");
        }

        var manifestPath = Path.Join(root, GpProjectManifest.FileName);
        if (!File.Exists(manifestPath))
        {
            throw new GpCliUsageException($"{root} holds no {GpProjectManifest.FileName}; run `honua-gp-devkit init` first or pass --project <dir>.");
        }

        GpProjectManifest manifest;
        try
        {
            manifest = GpProjectManifest.Load(manifestPath);
        }
        catch (InvalidDataException ex)
        {
            throw new GpCliUsageException(ex.Message);
        }

        var harness = GpCustomProjectScaffolder.ResolveHarnessRoot(manifest.HarnessRoot, root, manifest.ToolchainVersion);
        return (manifest, GpProjectDiscovery.Assess(manifest, root, new GpEnvironmentProbe(), harness, allowInstalledRestore: true));
    }

    private static async Task<int> FinishProjectTestAsync(GpProjectManifest manifest, string projectRoot, string harnessRoot, bool update)
    {
        Console.WriteLine($"project : {manifest.Name} ({(manifest.Language == GpProjectLanguage.Python ? "python" : "dotnet")}, {manifest.Entrypoint})");
        Console.WriteLine($"harness : {harnessRoot}");
        Console.WriteLine($"mode    : {(update ? "UPDATE (rewriting expected artifacts)" : "assert")}");
        var result = await GpCustomProjectTester.RunAsync(projectRoot, harnessRoot, update).ConfigureAwait(false);
        foreach (var line in result.Lines)
        {
            Console.WriteLine(line);
        }

        if (result.ReceiptPath is not null)
        {
            Console.WriteLine($"receipt : {result.ReceiptPath}");
        }

        if (result.Error is not null)
        {
            Console.Error.WriteLine($"error   : {result.Error}");
        }

        Console.WriteLine(result.Passed ? "summary : passed" : "summary : FAILED");
        return result.Passed ? 0 : 1;
    }

    private static int RunInit(string[] args)
    {
        string? language = null;
        string? name = null;
        string? output = null;
        string? harnessRoot = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--language" or "-l":
                    language = NextValue(args, ref i, "--language");
                    break;
                case "--name" or "-n":
                    name = NextValue(args, ref i, "--name");
                    break;
                case "--output" or "-o":
                    output = NextValue(args, ref i, "--output");
                    break;
                case "--harness-root":
                    harnessRoot = NextValue(args, ref i, "--harness-root");
                    break;
                default:
                    throw new GpCliUsageException($"Unknown option '{args[i]}'. Usage: honua-gp-devkit init --language python|dotnet --name <process> [--output <dir>] [--harness-root <checkout>]");
            }
        }

        var projectLanguage = (language ?? "").ToLowerInvariant() switch
        {
            "python" or "py" => GpProjectLanguage.Python,
            "dotnet" or "csharp" or "cs" => GpProjectLanguage.Dotnet,
            _ => throw new GpCliUsageException("--language must be python or dotnet."),
        };
        if (!GpCustomProjectScaffolder.TryValidateName(name, out var error))
        {
            throw new GpCliUsageException($"--name: {error}");
        }

        var projectDirectory = Path.GetFullPath(Path.Join(output ?? Directory.GetCurrentDirectory(), name!));
        var resolvedHarness = GpCustomProjectScaffolder.ResolveHarnessRoot(harnessRoot, projectDirectory);
        var plan = GpCustomProjectScaffolder.Plan(projectLanguage, name!, resolvedHarness);
        try
        {
            GpCustomProjectScaffolder.Apply(projectDirectory, plan);
        }
        catch (IOException ex)
        {
            throw new GpCliUsageException(ex.Message);
        }

        Console.WriteLine($"created : {projectDirectory}");
        Console.WriteLine($"template: {GpCustomProjectScaffolder.TemplateFor(projectLanguage)} from {GpCustomProjectScaffolder.TemplateSource}@{GpCustomProjectScaffolder.TemplateCommit[..10]} ({plan.Count} files)");
        Console.WriteLine($"harness : {resolvedHarness ?? "bundled .honua/toolchain (installed devkit version)"}");
        Console.WriteLine("next    : edit process/, then `honua-gp-devkit test --project " + projectDirectory + "`");
        return 0;
    }

    private static async Task<int> RunNew(string[] args)
    {
        if (args.Length == 0)
        {
            throw new GpCliUsageException(
                "Missing <processId>. Usage: honua gp new <id> [--kind geometry|gdal] [--output <dir>]");
        }

        var processId = args[0];
        var kind = GpProcessKind.Geometry;
        string? outputDir = null;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--kind" or "-k":
                    var kindRaw = NextValue(args, ref i, "--kind");
                    kind = kindRaw.ToLowerInvariant() switch
                    {
                        "geometry" or "managed" => GpProcessKind.Geometry,
                        "gdal" or "native" => GpProcessKind.Gdal,
                        _ => throw new GpCliUsageException(
                            $"Unknown --kind '{kindRaw}'. Expected 'geometry' or 'gdal'."),
                    };
                    break;
                case "--output" or "-o":
                    outputDir = NextValue(args, ref i, "--output");
                    break;
                default:
                    throw new GpCliUsageException($"Unknown option '{args[i]}'.");
            }
        }

        if (!GpScaffolder.TryValidateProcessId(processId, out var validationError))
        {
            throw new GpCliUsageException($"Invalid process id: {validationError}");
        }

        // Reuse the live P1 registration as the collision source of truth: the runner's
        // available ids are exactly the registered IProcessExecutor set.
        using var provider = BuildProvider();
        var executors = ResolveExecutors(provider);
        var runner = new GeoprocessingLocalRunner(executors);
        var existingIds = runner.AvailableProcessIds;

        GpScaffoldPlan plan;
        try
        {
            plan = GpScaffolder.Plan(processId, kind, existingIds);
        }
        catch (InvalidOperationException ex)
        {
            throw new GpCliUsageException(ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new GpCliUsageException(ex.Message);
        }

        if (outputDir is not null)
        {
            // Preview mode: write every rendered file under <outputDir>, untouched repo.
            Console.WriteLine($"Previewing scaffold for '{processId}' ({plan.Kind}) under {outputDir}:");
            // file.RelativePath is generated by GpScaffolder from a processId already validated
            // by TryValidateProcessId (dotted-segment identifier), so it is always a relative,
            // traversal-free path — never rooted or attacker-controlled.
            foreach (var file in plan.Files)
            {
                var target = Path.Join(outputDir, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, file.Contents).ConfigureAwait(false);
                Console.WriteLine($"  wrote {file.RelativePath}  ({file.Description})");
            }

            Console.WriteLine();
            Console.WriteLine("Preview only — no repo files were modified. To scaffold in place, omit --output.");
            Console.WriteLine();
            Console.WriteLine(plan.NextSteps);
            return 0;
        }

        // In-place mode: write the executor + fixture files at their real locations and
        // inject the one-line DI registration + catalog entry so the process is REGISTERED.
        var repoRoot = ResolveRepoRoot();
        if (repoRoot is null)
        {
            throw new GpCliUsageException(
                "Could not locate the repository root (no Honua.sln found walking up). "
                + "Run from inside the checkout, or use --output <dir> to preview the files instead.");
        }

        Console.WriteLine($"Scaffolding '{processId}' ({plan.Kind}) in {repoRoot}:");
        // file.RelativePath is generated by GpScaffolder from a processId already validated
        // by TryValidateProcessId (dotted-segment identifier), so it is always a relative,
        // traversal-free path — never rooted or attacker-controlled.
        foreach (var file in plan.Files)
        {
            var target = Path.Join(repoRoot, file.RelativePath);
            if (File.Exists(target))
            {
                throw new GpCliUsageException(
                    $"Refusing to overwrite existing file {file.RelativePath}. "
                    + "Remove it first or pick a different id.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, file.Contents).ConfigureAwait(false);
            Console.WriteLine($"  wrote {file.RelativePath}");
        }

        await InjectRegistrationAndCatalogAsync(repoRoot, processId, plan.Kind).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine(plan.NextSteps);
        return 0;
    }
}
