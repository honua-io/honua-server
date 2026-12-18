// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterClipJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterClipJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.clip";

    private const string GeoTiffContentType = "image/tiff; application=geotiff";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public IReadOnlySet<string> AcceptedRuntimeProfiles => NativeProfileSet;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var parameters = job.Spec.Parameters;
        var processId = GdalJobInputReader.ResolveProcessId(parameters);
        if (!string.Equals(processId, HandledProcessId, StringComparison.Ordinal))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Parsing clip inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid clip inputs: {sourceError}");
        }

        // Secondary base64 inputs share the same per-worker payload ceiling as
        // the primary source, otherwise a caller could bypass MaxArtifactBytes
        // by stuffing arbitrary bytes into the boundary WKB and consuming
        // worker memory at NTS read time.
        if (!GdalJobInputReader.TryGetBase64Input(parameters, "boundary", opts.MaxArtifactBytes, out var boundaryWkb, out var boundaryError))
        {
            Log.InvalidInputs(logger, job.OperationId, boundaryError);
            return JobExecutionResult.InvalidInput($"Invalid clip inputs: {boundaryError}");
        }

        Geometry boundary;
        try
        {
            boundary = new WKBReader { HandleSRID = true }.Read(boundaryWkb);
        }
        catch (ParseException ex)
        {
            Log.BoundaryParseFailed(logger, job.OperationId, ex);
            return JobExecutionResult.InvalidInput("Invalid clip inputs: boundary WKB could not be parsed.");
        }

        if (boundary == null || boundary.IsEmpty)
        {
            return JobExecutionResult.InvalidInput("Invalid clip inputs: boundary geometry is empty.");
        }

        if (!IsAreaGeometry(boundary))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid clip inputs: boundary must be a Polygon or MultiPolygon; got '{boundary.GeometryType}'.");
        }

        if ((GdalJobInputReader.TryGetInput(parameters, "boundarySrid", out var boundarySridRaw)
             || GdalJobInputReader.TryGetInput(parameters, "srid", out boundarySridRaw))
            && !string.IsNullOrWhiteSpace(boundarySridRaw))
        {
            if (!int.TryParse(boundarySridRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid) || srid <= 0)
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid clip inputs: 'boundarySrid' value '{boundarySridRaw}' is not a positive integer.");
            }
            boundary.SRID = srid;
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // All three second segments are fixed relative literal filenames, so
            // they can never be rooted and silently discard workspace.
            var inputPath = sourceInput.ReferencedPath ?? Path.Join(workspace, "input.tif");
            using var remoteInputScope = GdalRemoteInputScope.Trust(sourceInput.ReferencedPath);
            var cutlinePath = Path.Join(workspace, "cutline.geojson");
            var outputPath = Path.Join(workspace, "output.tif");
            var warpedPath = Path.Join(workspace, "warped.tif");

            // Bound the DECLARED pixel footprint before invoking GDAL so a
            // compressible GeoTIFF declaring enormous dimensions cannot force a
            // decompression-bomb allocation.
            if (!sourceInput.TryAdmit(opts, out var dimensionError))
            {
                return JobExecutionResult.InvalidInput($"Invalid raster input: {dimensionError}");
            }

            var cutlineEnvelope = boundary.EnvelopeInternal;
            var cutlineEpsg = boundary.SRID > 0 ? boundary.SRID : (int?)null;
            var preInfoDecision = GdalOutputGridGuard.EvaluateCutlineExtent(new GdalOutputGridGuard.CutlineGridCheck
            {
                Source = sourceInput,
                CutlineEnvelope = cutlineEnvelope,
                CutlineEpsg = cutlineEpsg,
                Options = opts,
            });
            if (!preInfoDecision.IsAdmitted && !preInfoDecision.RequiresProbe)
            {
                Log.InvalidInputs(logger, job.OperationId, preInfoDecision.Error);
                return JobExecutionResult.InvalidInput($"Invalid clip inputs: {preInfoDecision.Error}");
            }

            if (sourceInput.InlineBytes is { } inlineBytes)
            {
                await File.WriteAllBytesAsync(inputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
            }

            var cutlineGeoJson = WriteCutlineGeoJson(boundary);
            await File.WriteAllTextAsync(cutlinePath, cutlineGeoJson, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdalwarp clip", cancellationToken).ConfigureAwait(false);

            var args = new List<string>
            {
                "-overwrite",
                "-of", "GTiff",
                "-cutline", cutlinePath,
                "-crop_to_cutline",
                // Keep the cutline validity mask even when the input has no
                // nodata sentinel (zero may be a legitimate source value).
                "-dstalpha",
            };
            var inputProbe = await GdalRasterInputProbe.VerifyAsync(
                new RasterInputProbeRequest
                {
                    Runner = runner,
                    InputPath = inputPath,
                    Workspace = workspace,
                    Options = opts,
                    ExpectedETag = sourceInput.ExpectedETag,
                    ErrorPrefix = "Invalid clip inputs",
                },
                cancellationToken).ConfigureAwait(false);
            if (!inputProbe.IsAdmitted)
            {
                return inputProbe.Failure!;
            }

            var sourceInfoJson = inputProbe.RawJson;
            var postInfoDecision = GdalOutputGridGuard.EvaluateCutlineExtent(new GdalOutputGridGuard.CutlineGridCheck
            {
                Source = sourceInput,
                CutlineEnvelope = cutlineEnvelope,
                CutlineEpsg = cutlineEpsg,
                GdalInfoJson = sourceInfoJson,
                Options = opts,
            });
            if (!postInfoDecision.IsAdmitted && !postInfoDecision.RequiresProbe)
            {
                Log.InvalidInputs(logger, job.OperationId, postInfoDecision.Error);
                return JobExecutionResult.InvalidInput($"Invalid clip inputs: {postInfoDecision.Error}");
            }

            var sourceNoData = sourceInfoJson is null ? null : GdalNoData.ParseBandNoData(sourceInfoJson);
            if (sourceNoData.HasValue)
            {
                args.Add("-dstnodata");
                args.Add(sourceNoData.Value.ToString("R", CultureInfo.InvariantCulture));
            }
            sourceInput.AddReadPin(args);
            args.Add(inputPath);
            args.Add(warpedPath);

            if (postInfoDecision.RequiresProbe)
            {
                var probeFailure = await GdalOutputGridProbe.VerifyWarpOutputGridAsync(
                    runner,
                    args,
                    workspace,
                    opts,
                    minBytesPerPixel: 2L,
                    "Invalid clip inputs",
                    cancellationToken).ConfigureAwait(false);
                if (probeFailure is not null)
                {
                    Log.InvalidInputs(logger, job.OperationId, probeFailure.ErrorMessage ?? postInfoDecision.Error);
                    return probeFailure;
                }
            }

            await GdalCommandLog.LogCommandAsync(context, "gdalwarp", args, workspace, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(opts.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            GdalCommandResult result;
            try
            {
                using var warpScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff", "GeoJSON");
                result = await GdalRasterDriverAllowlist.RunAsync(runner, "gdalwarp", args, opts, workspace, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Log.ToolTimedOut(logger, job.OperationId, opts.ToolTimeout);
                return JobExecutionResult.Failed($"gdalwarp timed out after {opts.ToolTimeout}.");
            }

            if (!result.Succeeded)
            {
                Log.ToolFailed(logger, job.OperationId, result.ExitCode, GdalErrorSanitizer.TruncateForLog(result.StandardError));
                return JobExecutionResult.Failed(
                    $"gdalwarp exited with code {result.ExitCode}: {GdalErrorSanitizer.Sanitize(result.StandardError, workspace)}");
            }

            if (!File.Exists(warpedPath))
            {
                return JobExecutionResult.Failed("gdalwarp reported success but produced no output raster.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(warpedPath).Length == 0)
            {
                return JobExecutionResult.Failed("gdalwarp produced an empty output raster.");
            }

            const string MaskScript = "gdal_cutline_mask.py";
            var scriptPath = Path.Join(workspace, MaskScript);
            File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", MaskScript), scriptPath);
            using var maskScope = GdalDriverAllowlistScope.Allow("GTiff");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId, "python3", [scriptPath, warpedPath, outputPath],
                workspace, outputPath, GeoTiffContentType, "Clipped raster",
                "Encoding clipped raster artifact", "Clip completed", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static bool IsAreaGeometry(Geometry geometry)
        => geometry is Polygon or MultiPolygon;

    internal static string WriteCutlineGeoJson(Geometry boundary, string? crsName = null)
    {
        ArgumentNullException.ThrowIfNull(boundary);

        string? normalizedCrs = null;
        if (!string.IsNullOrWhiteSpace(crsName))
        {
            if (!GdalSrsToken.IsValid(crsName))
            {
                throw new ArgumentException($"Invalid cutline CRS token '{crsName}'.", nameof(crsName));
            }

            normalizedCrs = GdalSrsToken.Normalize(crsName);
        }
        else if (boundary.SRID > 0)
        {
            normalizedCrs = $"EPSG:{boundary.SRID.ToString(CultureInfo.InvariantCulture)}";
        }

        var geometryJson = new GeoJsonWriter().Write(boundary);
        using var geometryDocument = JsonDocument.Parse(geometryJson);
        using var stream = new MemoryStream(geometryJson.Length + 256);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "FeatureCollection");
            if (normalizedCrs is not null)
            {
                writer.WritePropertyName("crs");
                writer.WriteStartObject();
                writer.WriteString("type", "name");
                writer.WritePropertyName("properties");
                writer.WriteStartObject();
                writer.WriteString("name", normalizedCrs);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WritePropertyName("features");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("type", "Feature");
            writer.WritePropertyName("properties");
            writer.WriteStartObject();
            writer.WriteEndObject();
            writer.WritePropertyName("geometry");
            geometryDocument.RootElement.WriteTo(writer);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static partial class Log
    {
        [LoggerMessage(9250, LogLevel.Warning,
            "GDAL raster clip executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9251, LogLevel.Warning,
            "GDAL raster clip executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9252, LogLevel.Error,
            "GDAL raster clip executor failed job {OperationId}: gdalwarp exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9253, LogLevel.Error,
            "GDAL raster clip executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9256, LogLevel.Warning,
            "GDAL raster clip executor could not parse boundary WKB for job {OperationId}")]
        public static partial void BoundaryParseFailed(ILogger logger, string operationId, Exception exception);
    }
}
