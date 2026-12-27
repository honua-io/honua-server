// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalMultidimCoverageMetadataJobExecutor
{
    private readonly record struct YAxisReadRequest
    {
        public required IGdalCommandRunner Runner { get; init; }

        public required string VsiPath { get; init; }

        public required string MdimJson { get; init; }

        public required string Workspace { get; init; }

        public required CancellationToken JobCancellation { get; init; }
    }

    private readonly record struct ConvertRequest
    {
        public required IGdalCommandRunner Runner { get; init; }

        public required IJobExecutionContext Context { get; init; }

        public required string VsiIn { get; init; }

        public required string VsiOut { get; init; }

        public required string Workspace { get; init; }

        public required CancellationToken JobCancellation { get; init; }
    }

    private readonly record struct ConvertStageRequest
    {
        public required string OperationId { get; init; }

        public required IJobExecutionContext Context { get; init; }

        public required CloudStorageProvider Provider { get; init; }

        public required string Bucket { get; init; }

        public required string ObjectKey { get; init; }

        public string? LocalStorageRoot { get; init; }

        public required string VsiPath { get; init; }

        public required string MdimJson { get; init; }

        public required string Workspace { get; init; }

        public required CancellationToken JobCancellation { get; init; }
    }

    private async Task<(bool? YAxisAscending, string? ZarrRootPath, string VsiOut)> ReadYAxisAndConvertAsync(
        ConvertStageRequest stage,
        CancellationToken toolCancellation)
    {
        // Classic NetCDF raster views normalize rows to north-up, while
        // gdalmdimtranslate preserves storage order. Read only the Y coordinate
        // endpoints to bind the metadata to the actual multidimensional rows.
        var yAxisAscending = await ReadYAxisAscendingAsync(
            new YAxisReadRequest
            {
                Runner = runner,
                VsiPath = stage.VsiPath,
                MdimJson = stage.MdimJson,
                Workspace = stage.Workspace,
                JobCancellation = stage.JobCancellation,
            },
            toolCancellation).ConfigureAwait(false);

        var (zarrRootPath, vsiOut) = await ConvertToZarrAsync(stage, toolCancellation).ConfigureAwait(false);
        return (yAxisAscending, zarrRootPath, vsiOut);
    }

    private async Task<(string? ZarrRootPath, string VsiOut)> ConvertToZarrAsync(
        ConvertStageRequest stage,
        CancellationToken toolCancellation)
    {
        // Best-effort convert so pixel slices resolve through the existing Zarr
        // reader (ADR-0039 Path B). This is a multidimensional dataset, so use
        // gdalmdimtranslate rather than the classic-raster gdal_translate CLI.
        // The same derived store is what classic gdalinfo can open inside a
        // container: GDAL's netCDF driver refuses /vsi sources unless Linux
        // userfaultfd is available, and Docker's default seccomp blocks it.
        if (IsZarrSourceKey(stage.ObjectKey))
        {
            // Never run gdalmdimtranslate --overwrite over an existing Zarr store.
            return (null, stage.VsiPath.TrimEnd('/'));
        }

        var opts = options.CurrentValue;
        if (ValidateZarrConvertSize(stage.MdimJson, opts) is { } sizeError)
        {
            Log.ZarrConvertFailed(logger, stage.OperationId, sizeError);
            return (null, string.Empty);
        }

        string? zarrRootPath = DeriveZarrRootPath(stage.ObjectKey);
        var vsiOut = GdalVsiPath.Build(stage.Provider, stage.Bucket, zarrRootPath, stage.LocalStorageRoot);
        if (PathsOverlapOrMatch(stage.VsiPath, vsiOut))
        {
            Log.ZarrConvertFailed(logger, stage.OperationId, "refused Zarr conversion targeting the source path");
            return (null, stage.VsiPath.TrimEnd('/'));
        }

        using var derivedStoreScope = GdalRemoteInputScope.Trust(vsiOut);
        var convertResult = await RunConvertAsync(CreateConvertRequest(stage, vsiOut), toolCancellation).ConfigureAwait(false);
        if (convertResult is not { Succeeded: true })
        {
            LogZarrConvertFailure(stage, convertResult);
            zarrRootPath = null;
        }

        return (zarrRootPath, vsiOut);
    }

    private ConvertRequest CreateConvertRequest(ConvertStageRequest stage, string vsiOut) => new()
    {
        Runner = runner,
        Context = stage.Context,
        VsiIn = stage.VsiPath,
        VsiOut = vsiOut,
        Workspace = stage.Workspace,
        JobCancellation = stage.JobCancellation,
    };

    private void LogZarrConvertFailure(ConvertStageRequest stage, GdalCommandResult? convertResult)
    {
        var error = convertResult is null
            ? "gdalmdimtranslate timed out"
            : $"exit {convertResult.ExitCode}: {GdalErrorSanitizer.Sanitize(convertResult.StandardError, stage.Workspace)}";
        Log.ZarrConvertFailed(logger, stage.OperationId, error);
    }

    private static bool PathsOverlapOrMatch(string sourcePath, string targetPath)
    {
        var normalizedSource = sourcePath.TrimEnd('/');
        var normalizedTarget = targetPath.TrimEnd('/');
        if (string.Equals(normalizedSource, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedTarget.StartsWith(normalizedSource + "/", StringComparison.OrdinalIgnoreCase)
            || normalizedSource.StartsWith(normalizedTarget + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ValidateZarrConvertSize(string mdimJson, GdalWorkerOptions opts)
        => GdalMultidimConvertSizeGuard.Validate(mdimJson, opts);

    private static async Task<bool?> ReadYAxisAscendingAsync(
        YAxisReadRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var coordinate = FindYAxisCoordinate(request.MdimJson);
            if (coordinate is null)
            {
                return null;
            }

            var result = await request.Runner.RunAsync("gdalmdiminfo",
                new List<string> { "-array", coordinate, "-detailed", "-limit", "2", request.VsiPath },
                request.Workspace, cancellationToken).ConfigureAwait(false);
            return !result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput)
                ? null
                : ParseYAxisAscending(result.StandardOutput);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (OperationCanceledException) when (request.JobCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static string? FindYAxisCoordinate(string mdimJson)
    {
        using var structure = JsonDocument.Parse(mdimJson);
        if (structure.RootElement.ValueKind != JsonValueKind.Object ||
            !structure.RootElement.TryGetProperty("dimensions", out var dimensions) ||
            dimensions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? coordinate = null;
        foreach (var dimension in dimensions.EnumerateArray())
        {
            var candidate = ReadDimensionYCoordinate(dimension);
            if (candidate is null)
            {
                continue;
            }

            if (string.IsNullOrEmpty(candidate) || candidate.Length > 1024 || !candidate.StartsWith('/'))
            {
                return null;
            }

            if (coordinate is not null && coordinate != candidate)
            {
                return null; // Multiple grids need a variable-specific coordinate mapping.
            }

            coordinate = candidate;
        }

        return coordinate;
    }

    private static string? ReadDimensionYCoordinate(JsonElement dimension)
    {
        if (dimension.ValueKind != JsonValueKind.Object ||
            !dimension.TryGetProperty("indexing_variable", out var indexing))
        {
            return null;
        }

        var isYAxis = dimension.TryGetProperty("type", out var type) &&
            type.ValueKind == JsonValueKind.String && type.GetString() == "HORIZONTAL_Y";
        string? candidate = isYAxis && indexing.ValueKind == JsonValueKind.String ? indexing.GetString() : null;
        if (indexing.ValueKind != JsonValueKind.Object)
        {
            return candidate;
        }

        foreach (var variable in indexing.EnumerateObject())
        {
            if (variable.Value.ValueKind == JsonValueKind.Object &&
                (isYAxis || IsCfYAxis(variable.Value)) &&
                variable.Value.TryGetProperty("full_name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                return name.GetString();
            }
        }

        return candidate;
    }

    private static bool? ParseYAxisAscending(string output)
    {
        using var details = JsonDocument.Parse(output);
        if (details.RootElement.ValueKind != JsonValueKind.Object ||
            !details.RootElement.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        // GDAL's bounded output is [first, "[...]", last] for longer axes.
        var endpoints = values.EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.Number)
            .Select(value => value.GetDouble()).ToArray();
        return endpoints.Length == 2 && double.IsFinite(endpoints[0]) && double.IsFinite(endpoints[1])
            // codeql[cs/equality-on-floats]: equal parsed endpoints mean the axis direction is unknown; a tolerance would hide a real span
            && endpoints[1].CompareTo(endpoints[0]) is var comparison and not 0
            ? comparison > 0
            : null;
    }

    private static bool IsCfYAxis(JsonElement coordinate)
    {
        // The HDF5 driver used for remote NetCDF4 preserves CF coordinate
        // attributes but does not populate the dimension's HORIZONTAL_Y type.
        if (!coordinate.TryGetProperty("attributes", out var attributes) ||
            attributes.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return (attributes.TryGetProperty("axis", out var axis) &&
                axis.ValueKind == JsonValueKind.String && axis.GetString() == "Y") ||
            (attributes.TryGetProperty("standard_name", out var standardName) &&
                standardName.ValueKind == JsonValueKind.String &&
                standardName.GetString() is "latitude" or "projection_y_coordinate");
    }

    private static async Task<GdalCommandResult?> RunConvertAsync(
        ConvertRequest request,
        CancellationToken cancellationToken)
    {
        var args = new List<string> { "--overwrite", "-of", "Zarr", "-co", "ARRAY:COMPRESS=ZLIB", request.VsiIn, request.VsiOut };
        try
        {
            await GdalCommandLog.LogCommandAsync(request.Context, "gdalmdimtranslate", args, request.Workspace, cancellationToken).ConfigureAwait(false);
            return await request.Runner.RunAsync("gdalmdimtranslate", args, request.Workspace, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.JobCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
