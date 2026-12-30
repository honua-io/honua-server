// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;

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

        public string? RegistrationId { get; init; }

        public string? LocalStorageRoot { get; init; }

        public required string VsiPath { get; init; }

        public required string MdimJson { get; init; }

        public required string Workspace { get; init; }

        public required CancellationToken JobCancellation { get; init; }
    }

    private readonly record struct ZarrConversionError(string Code, string Detail);

    private readonly record struct ConvertStageOutcome
    {
        public bool? YAxisAscending { get; init; }

        public string? ZarrRootPath { get; init; }

        public required string VsiOut { get; init; }

        public ZarrConversionError? ZarrError { get; init; }
    }

    private sealed record CombinedArtifactInput
    {
        public required string MdimJson { get; init; }

        public string? InfoJson { get; init; }

        public string? ZarrRootPath { get; init; }

        public bool? YAxisAscending { get; init; }

        public ZarrConversionError? ZarrError { get; init; }
    }

    private sealed record PublishArtifactRequest
    {
        public required string OperationId { get; init; }

        public required CloudStorageProvider Provider { get; init; }

        public required long MaxArtifactBytes { get; init; }

        public string? EnrichmentWarning { get; init; }

        public required CombinedArtifactInput Artifact { get; init; }
    }

    private async Task<ConvertStageOutcome> ReadYAxisAndConvertAsync(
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

        var (zarrRootPath, vsiOut, zarrError) = await ConvertToZarrAsync(stage, toolCancellation).ConfigureAwait(false);
        return new ConvertStageOutcome
        {
            YAxisAscending = yAxisAscending,
            ZarrRootPath = zarrRootPath,
            VsiOut = vsiOut,
            ZarrError = zarrError,
        };
    }

    private async Task ReportEnrichmentWarningAsync(
        IJobExecutionContext context,
        (string OperationId, string Warning) entry,
        CancellationToken cancellationToken)
    {
        Log.EnrichmentFailed(logger, entry.OperationId, entry.Warning);
        await context.AppendLogAsync(
            new ExecutionLogEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Level = ExecutionLogLevel.Warning,
                Message = entry.Warning,
                Phase = "Reading coverage extent",
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobExecutionResult> PublishCombinedArtifactAsync(
        IJobExecutionContext context,
        PublishArtifactRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(85, "Publishing coverage metadata", cancellationToken).ConfigureAwait(false);

        var payload = Encoding.UTF8.GetBytes(BuildCombinedArtifact(request.Artifact));
        if (payload.Length > request.MaxArtifactBytes)
        {
            Log.ArtifactTooLarge(logger, request.OperationId, payload.Length, request.MaxArtifactBytes);
            return JobExecutionResult.Failed(
                $"Coverage metadata size {payload.Length} bytes exceeds configured MaxArtifactBytes={request.MaxArtifactBytes}.") with
            {
                ErrorCode = MultidimensionalCoverageProblemCodes.ScanSizeLimitExceeded,
                IsRetryable = false,
            };
        }

        var artifactUri = GdalDataUri.Build(MetadataContentType, payload);
        await context.PublishArtifactAsync(artifactUri, cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(100, "Coverage metadata completed", cancellationToken).ConfigureAwait(false);

        Log.MetadataCompleted(logger, request.OperationId, request.Provider.ToString(), payload.Length);
        return request.EnrichmentWarning is null
            ? JobExecutionResult.Succeeded()
            : JobExecutionResult.Succeeded([request.EnrichmentWarning]);
    }

    private static JobExecutionResult InvalidCoverageInput(string message)
        => JobExecutionResult.InvalidInput(message) with
        {
            ErrorCode = MultidimensionalCoverageProblemCodes.ScanInvalidInput,
        };

    private static string ClassifyMdimInfoFailureCode(string? standardError)
    {
        if (string.IsNullOrWhiteSpace(standardError))
        {
            return MultidimensionalCoverageProblemCodes.ScanFailed;
        }

        if (standardError.Contains("not recognized as", StringComparison.OrdinalIgnoreCase)
            || standardError.Contains("not a supported file format", StringComparison.OrdinalIgnoreCase)
            || standardError.Contains("unsupported file format", StringComparison.OrdinalIgnoreCase)
            || standardError.Contains("not a valid netcdf", StringComparison.OrdinalIgnoreCase)
            || standardError.Contains("unable to open", StringComparison.OrdinalIgnoreCase))
        {
            return MultidimensionalCoverageProblemCodes.ScanUnrecognizedFormat;
        }

        return MultidimensionalCoverageProblemCodes.ScanFailed;
    }

    private static string BuildCombinedArtifact(CombinedArtifactInput input)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("mdiminfo");
            using (var mdim = JsonDocument.Parse(input.MdimJson))
            {
                mdim.RootElement.WriteTo(writer);
            }

            WriteOptionalInfo(writer, input.InfoJson);
            if (input.YAxisAscending is { } ascending)
            {
                writer.WriteBoolean("yAxisAscending", ascending);
            }

            WriteZarrSection(writer, input.ZarrRootPath, input.ZarrError);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteOptionalInfo(Utf8JsonWriter writer, string? infoJson)
    {
        if (string.IsNullOrWhiteSpace(infoJson))
        {
            return;
        }

        try
        {
            using var info = JsonDocument.Parse(infoJson);
            writer.WritePropertyName("info");
            info.RootElement.WriteTo(writer);
        }
        catch (JsonException)
        {
            // gdalinfo emitted non-JSON; skip enrichment payload.
        }
    }

    private static void WriteZarrSection(Utf8JsonWriter writer, string? zarrRootPath, ZarrConversionError? zarrError)
    {
        if (!string.IsNullOrWhiteSpace(zarrRootPath))
        {
            writer.WriteStartObject("zarr");
            writer.WriteString("rootPath", zarrRootPath);
            writer.WriteEndObject();
        }

        if (zarrError is { } error)
        {
            writer.WriteStartObject("zarrError");
            writer.WriteString("code", error.Code);
            writer.WriteString("detail", error.Detail);
            writer.WriteEndObject();
        }
    }

    // Best-effort convert via gdalmdimtranslate (ADR-0039 Path B) so pixel slices resolve through the Zarr reader.
    private async Task<(string? ZarrRootPath, string VsiOut, ZarrConversionError? ZarrError)> ConvertToZarrAsync(
        ConvertStageRequest stage,
        CancellationToken toolCancellation)
    {
        if (IsZarrSourceKey(stage.ObjectKey))
        {
            // Never run gdalmdimtranslate --overwrite over an existing Zarr store.
            return (null, stage.VsiPath.TrimEnd('/'), null);
        }

        if (ValidateZarrConvertSize(stage.MdimJson, options.CurrentValue) is { } sizeError)
        {
            Log.ZarrConvertFailed(logger, stage.OperationId, sizeError);
            var code = MultidimensionalCoverageProblemCodes.ScanSizeLimitExceeded;
            return (null, string.Empty, new ZarrConversionError(code, MultidimensionalCoverageProblemCodes.DescribeSafeDetail(code)));
        }

        var normalizedObjectKey = stage.ObjectKey.TrimStart('/').TrimEnd('/');
        var zarrRootPath = DeriveZarrRootPath(normalizedObjectKey, stage.RegistrationId);
        var vsiOut = GdalVsiPath.Build(stage.Provider, stage.Bucket, zarrRootPath, stage.LocalStorageRoot);
        if (PathsOverlapOrMatch(stage.VsiPath, vsiOut))
        {
            Log.ZarrConvertFailed(logger, stage.OperationId, "refused Zarr conversion targeting the source path");
            return ZarrFailure(stage.VsiPath.TrimEnd('/'), MultidimensionalCoverageProblemCodes.DerivedZarrFailed);
        }

        using var derivedStoreScope = GdalRemoteInputScope.Trust(vsiOut);
        var ownershipRequest = CreateOwnershipRequest(stage, vsiOut, normalizedObjectKey);
        return await ConvertVerifiedDestinationAsync(
            stage,
            new VerifiedConvertTarget(ownershipRequest, zarrRootPath),
            toolCancellation).ConfigureAwait(false);
    }

    private readonly record struct VerifiedConvertTarget(
        GdalDerivedZarrOwnership.OwnershipRequest Ownership,
        string ZarrRootPath);

    private async Task<(string? ZarrRootPath, string VsiOut, ZarrConversionError? ZarrError)> ConvertVerifiedDestinationAsync(
        ConvertStageRequest stage,
        VerifiedConvertTarget target,
        CancellationToken toolCancellation)
    {
        var ownershipRequest = target.Ownership;
        var vsiOut = ownershipRequest.DestinationPath;
        var (ownershipStatus, ownershipReason) = await GdalDerivedZarrOwnership
            .CheckAsync(ownershipRequest, toolCancellation).ConfigureAwait(false);
        if (ownershipStatus is not (DerivedZarrOwnershipStatus.Absent or DerivedZarrOwnershipStatus.Owned))
        {
            Log.ZarrConvertFailed(logger, stage.OperationId, ownershipReason ?? "refused Zarr conversion over unowned destination");
            return ZarrFailure(vsiOut, ownershipStatus == DerivedZarrOwnershipStatus.TimedOut
                ? MultidimensionalCoverageProblemCodes.ScanTimeout
                : MultidimensionalCoverageProblemCodes.DerivedZarrFailed);
        }

        // Claiming before conversion keeps a partly written store retryable by its own registration.
        if (ownershipStatus == DerivedZarrOwnershipStatus.Absent
            && await ClaimDestinationAsync(stage, ownershipRequest, toolCancellation).ConfigureAwait(false) is { } claimFailureCode)
        {
            return ZarrFailure(vsiOut, claimFailureCode);
        }

        var convertResult = await RunConvertAsync(CreateConvertRequest(stage, vsiOut), toolCancellation).ConfigureAwait(false);
        if (convertResult is not { Succeeded: true })
        {
            LogZarrConvertFailure(stage, convertResult);
            return ZarrFailure(vsiOut, convertResult is null
                ? MultidimensionalCoverageProblemCodes.ScanTimeout
                : MultidimensionalCoverageProblemCodes.DerivedZarrFailed);
        }

        return (target.ZarrRootPath, vsiOut, null);
    }

    private async Task<string?> ClaimDestinationAsync(
        ConvertStageRequest stage,
        GdalDerivedZarrOwnership.OwnershipRequest ownership,
        CancellationToken toolCancellation)
    {
        var claim = await GdalDerivedZarrOwnership.WriteMarkerAsync(ownership, toolCancellation).ConfigureAwait(false);
        if (claim.Status == DerivedZarrMarkerWriteStatus.Written)
        {
            return null;
        }

        Log.ZarrConvertFailed(logger, stage.OperationId, claim.Reason ?? "failed to write derived Zarr ownership marker");
        return claim.Status == DerivedZarrMarkerWriteStatus.TimedOut
            ? MultidimensionalCoverageProblemCodes.ScanTimeout
            : MultidimensionalCoverageProblemCodes.DerivedZarrFailed;
    }

    private static (string? ZarrRootPath, string VsiOut, ZarrConversionError? ZarrError) ZarrFailure(string vsiOut, string code)
        => (null, vsiOut, new ZarrConversionError(code, MultidimensionalCoverageProblemCodes.DescribeSafeDetail(code)));

    private GdalDerivedZarrOwnership.OwnershipRequest CreateOwnershipRequest(
        ConvertStageRequest stage,
        string vsiOut,
        string normalizedObjectKey)
    {
        return new GdalDerivedZarrOwnership.OwnershipRequest
        {
            Runner = runner,
            Context = stage.Context,
            DestinationPath = vsiOut,
            SourceObjectKey = normalizedObjectKey,
            RegistrationId = stage.RegistrationId,
            Workspace = stage.Workspace,
            IsRemote = IsRemoteVsi(vsiOut),
            JobCancellation = stage.JobCancellation,
        };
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

        var dimensionFullName = dimension.TryGetProperty("full_name", out var dimName) && dimName.ValueKind == JsonValueKind.String
            ? dimName.GetString()
            : null;
        foreach (var variable in indexing.EnumerateObject())
        {
            if (variable.Value.ValueKind == JsonValueKind.Object && (isYAxis || IsCfYAxis(variable.Value)))
            {
                if (variable.Value.TryGetProperty("full_name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    return name.GetString();
                }

                // GDAL 3.8 omits full_name on indexing_variable entries and carries it on the parent dimension.
                return !string.IsNullOrEmpty(dimensionFullName) ? dimensionFullName : "/" + variable.Name;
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
        if (endpoints.Length != 2 || !double.IsFinite(endpoints[0]) || !double.IsFinite(endpoints[1]))
        {
            return null;
        }

        // codeql[cs/equality-on-floats]: equal parsed endpoints mean the axis direction is unknown; a tolerance would hide a real span
        return endpoints[1].CompareTo(endpoints[0]) is var comparison and not 0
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

    private async Task<GdalCommandResult?> RunConvertAsync(
        ConvertRequest request,
        CancellationToken cancellationToken)
    {
        var args = new List<string> { "--overwrite", "-of", "Zarr", "-co", "ARRAY:COMPRESS=ZLIB", request.VsiIn, request.VsiOut };
        var result = await RunMdimTranslateOnceAsync(request, args, cancellationToken).ConfigureAwait(false);
        if (result is not { Succeeded: false }
            || !result.StandardError.Contains("Unknown option name '--overwrite'", StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        // GDAL 3.8 does not support --overwrite on gdalmdimtranslate; clear any prior local output dir and retry.
        if (!IsRemoteVsi(request.VsiOut) && Directory.Exists(request.VsiOut))
        {
            GdalScratch.TryCleanup(request.VsiOut, logger);
        }

        RasterExecutionRecorder.Current?.ForgetToolFailure();
        var retryArgs = new List<string> { "-of", "Zarr", "-co", "ARRAY:COMPRESS=ZLIB", request.VsiIn, request.VsiOut };
        return await RunMdimTranslateOnceAsync(request, retryArgs, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<GdalCommandResult?> RunMdimTranslateOnceAsync(
        ConvertRequest request,
        List<string> args,
        CancellationToken cancellationToken)
    {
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
