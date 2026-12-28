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
