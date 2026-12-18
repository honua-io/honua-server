// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterizeJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterizeJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "conversion.rasterize";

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
        await context.ReportProgressAsync(5, "Parsing rasterize inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!TryBuildBurnArgs(parameters, out var burnArgs, out var burnError))
        {
            return JobExecutionResult.InvalidInput($"Invalid rasterize inputs: {burnError}");
        }

        if (!TryBuildGridArgs(parameters, opts, out var gridArgs, out var targetCellSize, out var gridError))
        {
            return JobExecutionResult.InvalidInput($"Invalid rasterize inputs: {gridError}");
        }

        if (!GdalJobInputReader.TryGetBase64Input(parameters, "source", opts.MaxArtifactBytes, out var sourceBytes, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid rasterize inputs: {sourceError}");
        }

        // Bound caller-controlled output resolution before gdal_rasterize derives the
        // grid from input extent / cellSize. Fail closed when no finite GeoJSON envelope
        // can be parsed unless the input is explicitly an empty GeoJSON FeatureCollection.
        if (targetCellSize is double cellSize)
        {
            if (GdalVectorEnvelopeReader.TryReadEnvelope(sourceBytes, out var envelope))
            {
                if (!GdalOutputGridGuard.TryAdmitResolution(
                        envelope.Width, envelope.Height, cellSize, cellSize, opts, out var resolutionError))
                {
                    return JobExecutionResult.InvalidInput($"Invalid rasterize inputs: {resolutionError}");
                }
            }
            else if (!IsEmptyGeoJsonFeatureCollection(sourceBytes))
            {
                return JobExecutionResult.InvalidInput(
                    "Invalid rasterize inputs: could not determine a finite GeoJSON extent to bound 'cellSize'; " +
                    "supply valid GeoJSON or specify explicit 'width' and 'height'.");
            }
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Both second segments are fixed relative literal filenames, so they can
            // never be rooted and silently discard workspace.
            var inputPath = Path.Join(workspace, "input.geojson");
            var outputPath = Path.Join(workspace, "output.tif");
            await File.WriteAllBytesAsync(inputPath, sourceBytes, cancellationToken).ConfigureAwait(false);

            var args = new List<string> { "-of", "GTiff" };
            args.AddRange(burnArgs);
            args.AddRange(gridArgs);

            if (GdalJobInputReader.TryGetInput(parameters, "nodata", out var nodataRaw) && !string.IsNullOrWhiteSpace(nodataRaw))
            {
                if (!double.TryParse(nodataRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var nodata)
                    || double.IsNaN(nodata) || double.IsInfinity(nodata))
                {
                    return JobExecutionResult.InvalidInput(
                        $"Invalid rasterize inputs: 'nodata' must be a finite number; got '{nodataRaw}'.");
                }
                var nodataLiteral = nodata.ToString("R", CultureInfo.InvariantCulture);
                args.Add("-init");
                args.Add(nodataLiteral);
                args.Add("-a_nodata");
                args.Add(nodataLiteral);
            }

            args.Add(inputPath);
            args.Add(outputPath);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Running gdal_rasterize", cancellationToken).ConfigureAwait(false);

            using var driverScope = GdalDriverAllowlistScope.Allow("GeoJSON", "GTiff");
            return await GdalToolExecution.RunAndPublishAsync(
                runner, context, opts, logger, job.OperationId,
                "gdal_rasterize", args, workspace, outputPath,
                GeoTiffContentType, "Rasterized raster",
                "Encoding rasterized raster artifact", "Rasterize completed",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static bool TryBuildBurnArgs(
        IReadOnlyDictionary<string, string> parameters,
        out List<string> args,
        out string failure)
    {
        args = [];
        failure = "";

        var hasBurn = GdalJobInputReader.TryGetInput(parameters, "burnValue", out var burnRaw) && !string.IsNullOrWhiteSpace(burnRaw);
        var hasAttribute = GdalJobInputReader.TryGetInput(parameters, "attribute", out var attrRaw) && !string.IsNullOrWhiteSpace(attrRaw);

        if (hasBurn == hasAttribute)
        {
            failure = "supply exactly one of 'burnValue' or 'attribute'";
            return false;
        }

        if (hasBurn)
        {
            if (!double.TryParse(burnRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var burn)
                || double.IsNaN(burn) || double.IsInfinity(burn))
            {
                failure = $"'burnValue' must be a finite number; got '{burnRaw}'";
                return false;
            }
            args.Add("-burn");
            args.Add(burn.ToString("R", CultureInfo.InvariantCulture));
            return true;
        }

        if (!GdalFieldName.IsValid(attrRaw))
        {
            failure = $"'attribute' must match ^[A-Za-z_][A-Za-z0-9_]*$; got '{attrRaw}'";
            return false;
        }
        args.Add("-a");
        args.Add(attrRaw.Trim());
        return true;
    }

    private static bool TryBuildGridArgs(
        IReadOnlyDictionary<string, string> parameters,
        GdalWorkerOptions options,
        out List<string> args,
        out double? cellSize,
        out string failure)
    {
        args = [];
        cellSize = null;
        failure = "";

        var hasCellSize = GdalJobInputReader.TryGetInput(parameters, "cellSize", out var cellRaw) && !string.IsNullOrWhiteSpace(cellRaw);
        var hasWidth = GdalJobInputReader.TryGetInput(parameters, "width", out var widthRaw) && !string.IsNullOrWhiteSpace(widthRaw);
        var hasHeight = GdalJobInputReader.TryGetInput(parameters, "height", out var heightRaw) && !string.IsNullOrWhiteSpace(heightRaw);

        if (hasCellSize)
        {
            if (hasWidth || hasHeight)
            {
                failure = "supply either 'cellSize' or 'width'+'height', not both";
                return false;
            }
            if (!double.TryParse(cellRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var cell)
                || double.IsNaN(cell) || double.IsInfinity(cell) || cell <= 0d)
            {
                failure = $"'cellSize' must be a positive finite number; got '{cellRaw}'";
                return false;
            }
            var cellLiteral = cell.ToString("R", CultureInfo.InvariantCulture);
            args.Add("-tr");
            args.Add(cellLiteral);
            args.Add(cellLiteral);
            cellSize = cell;
            return true;
        }

        if (hasWidth && hasHeight)
        {
            if (!int.TryParse(widthRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) || width < 1
                || !int.TryParse(heightRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) || height < 1)
            {
                failure = "'width' and 'height' must be positive integers";
                return false;
            }
            // Bound the attacker-controlled OUTPUT grid before gdal_rasterize allocates
            // a width×height output raster, closing the output-allocation OOM vector.
            // Reuses the same caps the input dimension guard applies.
            if (!GdalOutputGridGuard.TryAdmit(width, height, options, out failure))
            {
                return false;
            }
            args.Add("-ts");
            args.Add(width.ToString(CultureInfo.InvariantCulture));
            args.Add(height.ToString(CultureInfo.InvariantCulture));
            return true;
        }

        failure = "supply either 'cellSize' or both 'width' and 'height' to define the output grid";
        return false;
    }

    private static bool IsEmptyGeoJsonFeatureCollection(byte[] sourceBytes)
    {
        try
        {
            using var document = JsonDocument.Parse(sourceBytes);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                && string.Equals(typeElement.GetString(), "FeatureCollection", StringComparison.Ordinal)
                && document.RootElement.TryGetProperty("features", out var featuresElement)
                && featuresElement.ValueKind == JsonValueKind.Array
                && featuresElement.GetArrayLength() == 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9410, LogLevel.Warning,
            "GDAL rasterize executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9411, LogLevel.Warning,
            "GDAL rasterize executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);
    }
}
