// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterZonalStatisticsJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<GdalRasterZonalStatisticsJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "raster.zonal-statistics";

    private const string ScalarContentType = "application/json";

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    // Mirrors ProcessPlanValidator.RasterZonalStatisticValues so the worker
    // refuses values the validator would have rejected.
    private static readonly FrozenSet<string> SupportedStatistics =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "count", "sum", "mean", "min", "max", "stddev", "variance"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Candidate attribute names ZoneId probes, in preference order.
    private static readonly string[] ZoneIdAttributeNames = ["id", "ID", "Id"];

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
        await context.ReportProgressAsync(5, "Parsing zonal statistics inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var sourceInput, out var sourceError))
        {
            Log.InvalidInputs(logger, job.OperationId, sourceError);
            return JobExecutionResult.InvalidInput($"Invalid zonal statistics inputs: {sourceError}");
        }

        // Secondary base64 inputs (zone polygons) share the same per-worker
        // payload ceiling as the primary source so a caller cannot bypass
        // MaxArtifactBytes via inline GeoJSON and consume worker memory at
        // parse time.
        if (!GdalJobInputReader.TryGetBase64Input(parameters, "zones", opts.MaxArtifactBytes, out var zonesBytes, out var zonesError))
        {
            Log.InvalidInputs(logger, job.OperationId, zonesError);
            return JobExecutionResult.InvalidInput(
                $"Invalid zonal statistics inputs: {zonesError}. Layer-resolved zones via zonesLayerId are deferred — supply 'zones' as an inline base64 GeoJSON FeatureCollection.");
        }

        FeatureCollection zones;
        string? zonesCrsName;
        int? zonesSrid;
        try
        {
            var zonesJsonText = Encoding.UTF8.GetString(zonesBytes);
            zonesCrsName = TryExtractGeoJsonCrsName(zonesJsonText, out zonesSrid);
            using var reader = new StringReader(zonesJsonText);
            zones = new GeoJsonReader().Read<FeatureCollection>(reader.ReadToEnd())
                ?? throw new InvalidOperationException("GeoJSON parser returned null.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            Log.ZonesParseFailed(logger, job.OperationId, ex);
            return JobExecutionResult.InvalidInput(
                "Invalid zonal statistics inputs: 'zones' could not be parsed as a GeoJSON FeatureCollection.");
        }

        if (!TryExtractGeoJsonCrsName(zonesBytes, out var validatedCrsName, out var crsError))
        {
            Log.InvalidInputs(logger, job.OperationId, crsError);
            return JobExecutionResult.InvalidInput($"Invalid zonal statistics inputs: {crsError}");
        }

        if (!string.IsNullOrEmpty(validatedCrsName))
        {
            zonesCrsName = validatedCrsName;
        }

        if ((GdalJobInputReader.TryGetInput(parameters, "zonesSrid", out var zonesSridRaw)
             || GdalJobInputReader.TryGetInput(parameters, "srid", out zonesSridRaw))
            && !string.IsNullOrWhiteSpace(zonesSridRaw))
        {
            if (!int.TryParse(zonesSridRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedZonesSrid) || parsedZonesSrid <= 0)
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid zonal statistics inputs: 'zonesSrid' value '{zonesSridRaw}' is not a positive integer.");
            }
            zonesSrid = parsedZonesSrid;
            zonesCrsName = $"EPSG:{parsedZonesSrid.ToString(CultureInfo.InvariantCulture)}";
        }

        if (zones.Count == 0)
        {
            return JobExecutionResult.InvalidInput(
                "Invalid zonal statistics inputs: 'zones' contained no features.");
        }

        // Bound the cumulative per-zone work BEFORE the loop runs: each zone drives
        // its own clip + statistics subprocess pair, so an unbounded zone count
        // (or a handful of pathologically dense polygons) is a resource DoS even
        // under the per-invocation ToolTimeout.
        if (!GdalZoneAdmission.TryAdmit(zones, opts, out var zoneError))
        {
            Log.InvalidInputs(logger, job.OperationId, zoneError);
            return JobExecutionResult.InvalidInput($"Invalid zonal statistics inputs: {zoneError}");
        }

        var band = 1;
        if (GdalJobInputReader.TryGetInput(parameters, "band", out var bandRaw)
            && (!int.TryParse(bandRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out band) || band < 1))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid zonal statistics inputs: 'band' value '{bandRaw}' is not a positive integer.");
        }

        var requestedStatistics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "count", "mean", "stddev", "min", "max", "sum"
        };
        if (GdalJobInputReader.TryGetInput(parameters, "statistics", out var statsRaw)
            && !string.IsNullOrWhiteSpace(statsRaw))
        {
            var statTokens = statsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (statTokens.Length == 0)
            {
                // 'statistics' supplied but empty after splitting (e.g. ',' or
                // ' , ,'). Reject explicitly so callers do not silently end up
                // with an empty requested set; matches the submit-time
                // validator's comma-only rejection.
                return JobExecutionResult.InvalidInput(
                    $"Invalid zonal statistics inputs: 'statistics' must be a comma-separated list of names from " +
                    $"(count, sum, mean, min, max, stddev, variance); got '{statsRaw}'.");
            }
            requestedStatistics.Clear();
            foreach (var token in statTokens)
            {
                if (!SupportedStatistics.Contains(token))
                {
                    return JobExecutionResult.InvalidInput(
                        $"Invalid zonal statistics inputs: statistic '{token}' is not in the allowed set " +
                        "(count, sum, mean, min, max, stddev, variance).");
                }
                requestedStatistics.Add(token);
            }
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // Second segment is a fixed relative literal filename, so it can never be
            // rooted and silently discard workspace.
            var inputPath = sourceInput.ReferencedPath ?? Path.Join(workspace, "input.tif");
            using var remoteInputScope = GdalRemoteInputScope.Trust(sourceInput.ReferencedPath);

            // Bound the DECLARED pixel footprint before any native tool runs
            // so a compressible GeoTIFF declaring enormous dimensions cannot force a
            // decompression-bomb allocation.
            if (!sourceInput.TryAdmit(opts, out var dimensionError))
            {
                Log.InvalidInputs(logger, job.OperationId, dimensionError);
                return JobExecutionResult.InvalidInput($"Invalid zonal statistics inputs: {dimensionError}");
            }

            if (sourceInput.InlineBytes is { } inlineBytes)
            {
                await File.WriteAllBytesAsync(inputPath, inlineBytes, cancellationToken).ConfigureAwait(false);
            }

            string? sourceInfoJson = null;
            var probedSourceInfo = false;
            var zonalResults = new List<ZonalRow>();
            var index = 0;
            foreach (var feature in zones)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var zoneIndex = index++;
                var geometry = feature.Geometry;
                if (geometry is null || geometry.IsEmpty)
                {
                    zonalResults.Add(ZonalRow.Skipped(zoneIndex, ZoneId(feature, zoneIndex), "empty geometry"));
                    continue;
                }
                if (geometry is not Polygon and not MultiPolygon)
                {
                    zonalResults.Add(ZonalRow.Skipped(zoneIndex, ZoneId(feature, zoneIndex),
                        $"unsupported geometry '{geometry.GeometryType}'"));
                    continue;
                }

                var zoneEnvelope = geometry.EnvelopeInternal;
                var effectiveZoneSrid = zonesSrid is > 0 ? zonesSrid : (geometry.SRID > 0 ? geometry.SRID : (int?)null);
                var zoneGridDecision = GdalOutputGridGuard.EvaluateCutlineExtent(new GdalOutputGridGuard.CutlineGridCheck
                {
                    Source = sourceInput,
                    CutlineEnvelope = zoneEnvelope,
                    CutlineEpsg = effectiveZoneSrid,
                    CutlineCrsName = zonesCrsName,
                    GdalInfoJson = sourceInfoJson,
                    Options = opts,
                });
                if (!zoneGridDecision.IsAdmitted && !zoneGridDecision.RequiresProbe)
                {
                    Log.InvalidInputs(logger, job.OperationId, zoneGridDecision.Error);
                    return JobExecutionResult.InvalidInput($"Invalid zonal statistics inputs: {zoneGridDecision.Error}");
                }

                if (!probedSourceInfo)
                {
                    probedSourceInfo = true;
                    var inputProbe = await new RasterProbeSession(runner, workspace, opts) { ErrorPrefix = "Invalid zonal statistics inputs" }
                        .VerifyPathAsync(inputPath, sourceInput.ExpectedETag, cancellationToken).ConfigureAwait(false);
                    if (!inputProbe.IsAdmitted)
                    {
                        return inputProbe.Failure!;
                    }

                    sourceInfoJson = inputProbe.RawJson;
                    zoneGridDecision = GdalOutputGridGuard.EvaluateCutlineExtent(new GdalOutputGridGuard.CutlineGridCheck
                    {
                        Source = sourceInput,
                        CutlineEnvelope = zoneEnvelope,
                        CutlineEpsg = effectiveZoneSrid,
                        CutlineCrsName = zonesCrsName,
                        GdalInfoJson = sourceInfoJson,
                        Options = opts,
                    });
                    if (!zoneGridDecision.IsAdmitted && !zoneGridDecision.RequiresProbe)
                    {
                        Log.InvalidInputs(logger, job.OperationId, zoneGridDecision.Error);
                        return JobExecutionResult.InvalidInput($"Invalid zonal statistics inputs: {zoneGridDecision.Error}");
                    }
                }

                // Both second segments are generated relative literals (an internal
                // zero-based loop counter, never user input), so neither can be rooted
                // and silently discard workspace.
                if (zonesSrid is > 0 && geometry.SRID <= 0)
                {
                    geometry.SRID = zonesSrid.Value;
                }
                var cutlinePath = Path.Join(workspace, $"cutline-{zoneIndex}.geojson");
                var clippedPath = Path.Join(workspace, $"clipped-{zoneIndex}.tif");
                try
                {
                    var cutlineGeoJson = GdalRasterClipJobExecutor.WriteCutlineGeoJson(geometry, zonesCrsName);
                    await File.WriteAllTextAsync(cutlinePath, cutlineGeoJson, Encoding.UTF8, cancellationToken)
                        .ConfigureAwait(false);

                    var clipArgs = new List<string>
                    {
                        "-overwrite",
                        "-of", "GTiff",
                        "-cutline", cutlinePath,
                        "-crop_to_cutline",
                        "-dstalpha",
                        "-b", band.ToString(CultureInfo.InvariantCulture),
                    };
                    sourceInput.AddReadPin(clipArgs);
                    clipArgs.Add(inputPath);
                    clipArgs.Add(clippedPath);

                    if (zoneGridDecision.RequiresProbe)
                    {
                        var probeFailure = await GdalOutputGridProbe.VerifyWarpOutputGridAsync(
                            runner,
                            clipArgs,
                            workspace,
                            opts,
                            minBytesPerPixel: 2L,
                            "Invalid zonal statistics inputs",
                            cancellationToken).ConfigureAwait(false);
                        if (probeFailure is not null)
                        {
                            Log.InvalidInputs(logger, job.OperationId, probeFailure.ErrorMessage ?? zoneGridDecision.Error);
                            return probeFailure;
                        }
                    }

                    await context.ReportProgressAsync(
                        PercentForZone(zoneIndex, zones.Count, 10, 80),
                        $"Clipping zone {zoneIndex + 1}/{zones.Count}",
                        cancellationToken).ConfigureAwait(false);

                    // ToolTimeout is documented as the per-invocation ceiling.
                    // Each clip/statistics call gets its own CTS so a multi-zone
                    // job whose cumulative runtime exceeds the per-tool ceiling is
                    // not aborted unless an individual invocation actually hangs.
                    await GdalCommandLog.LogCommandAsync(context, "gdalwarp", clipArgs, workspace, cancellationToken).ConfigureAwait(false);

                    GdalCommandResult clipResult;
                    using (var clipTimeoutCts = new CancellationTokenSource(opts.ToolTimeout))
                    using (var clipLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, clipTimeoutCts.Token))
                    {
                        try
                        {
                            using var clipScope = GdalDriverAllowlistScope.AllowRasterTool(opts, "GTiff", "GeoJSON");
                            clipResult = await GdalRasterDriverAllowlist.RunAsync(runner, "gdalwarp", clipArgs, opts, workspace, clipLinked.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (clipTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            Log.ToolTimedOut(logger, job.OperationId, opts.ToolTimeout);
                            return JobExecutionResult.Failed($"gdalwarp timed out after {opts.ToolTimeout}.");
                        }
                    }

                    if (!clipResult.Succeeded || !File.Exists(clippedPath))
                    {
                        zonalResults.Add(ZonalRow.Skipped(zoneIndex, ZoneId(feature, zoneIndex),
                            $"gdalwarp clip failed: {GdalErrorSanitizer.Sanitize(clipResult.StandardError, workspace)}"));
                        continue;
                    }

                    // gdalinfo rounds its displayed mean and does not expose an exact
                    // valid count. Read every valid cell in bounded windows instead;
                    // percentages cannot reconstruct counts reliably on large rasters.
                    const string StatisticsScript = "gdal_zonal_statistics.py";
                    var scriptPath = Path.Join(workspace, StatisticsScript);
                    File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", StatisticsScript), scriptPath, overwrite: true);
                    var infoArgs = new List<string> { scriptPath, clippedPath };
                    await GdalCommandLog.LogCommandAsync(context, "python3", infoArgs, workspace, cancellationToken).ConfigureAwait(false);

                    var (infoResult, infoTimeoutFailure) = await RunZonalStatsScriptAsync(
                        new ZonalStatsRunRequest
                        {
                            Arguments = infoArgs,
                            Workspace = workspace,
                            ToolTimeout = opts.ToolTimeout,
                            OperationId = job.OperationId,
                        },
                        cancellationToken).ConfigureAwait(false);
                    if (infoTimeoutFailure is not null || infoResult is null)
                    {
                        return infoTimeoutFailure ?? JobExecutionResult.Failed("Zonal statistics did not produce a result.");
                    }

                    if (!infoResult.Succeeded)
                    {
                        zonalResults.Add(ZonalRow.Skipped(zoneIndex, ZoneId(feature, zoneIndex),
                            $"Zonal statistics failed: {GdalErrorSanitizer.Sanitize(infoResult.StandardError, workspace)}"));
                        continue;
                    }

                    try
                    {
                        // gdalwarp -b <band> writes the requested input band as
                        // output band 1 (single-band raster); read stats from band
                        // 1 of the clipped output even though the source band can
                        // be any positive index. The original 'band' index is kept
                        // separately and emitted onto the artifact below.
                        const int ClippedOutputBand = 1;
                        var stats = ExtractZoneStatistics(infoResult.StandardOutput, ClippedOutputBand, requestedStatistics);
                        zonalResults.Add(new ZonalRow(zoneIndex, ZoneId(feature, zoneIndex), stats, SkipReason: null));
                    }
                    catch (JsonException ex)
                    {
                        Log.ZoneStatisticsParseFailed(logger, job.OperationId, zoneIndex, ex);
                        zonalResults.Add(ZonalRow.Skipped(zoneIndex, ZoneId(feature, zoneIndex),
                            "Zonal statistics JSON parse error."));
                    }
                }
                finally
                {
                    GdalOutputGridProbe.TryDeleteFile(clippedPath);
                    GdalOutputGridProbe.TryDeleteFile(cutlinePath);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(90, "Projecting zonal scalar artifact", cancellationToken).ConfigureAwait(false);

            var scalar = BuildScalar(band, requestedStatistics, zonalResults);
            var payload = Encoding.UTF8.GetBytes(scalar);
            if (payload.Length > opts.MaxArtifactBytes)
            {
                Log.ArtifactTooLarge(logger, job.OperationId, payload.Length, opts.MaxArtifactBytes);
                return JobExecutionResult.Failed(
                    $"Scalar artifact size {payload.Length} bytes exceeds configured MaxArtifactBytes={opts.MaxArtifactBytes}.");
            }

            var artifactUri = GdalDataUri.Build(ScalarContentType, payload);
            await context.PublishArtifactAsync(artifactUri, cancellationToken).ConfigureAwait(false);
            await context.ReportProgressAsync(100, "Zonal statistics completed", cancellationToken).ConfigureAwait(false);

            Log.OperationCompleted(logger, job.OperationId, zonalResults.Count, payload.Length);
            return JobExecutionResult.Succeeded();
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private static int PercentForZone(int zoneIndex, int zoneCount, int from, int to)
    {
        if (zoneCount <= 0)
        {
            return to;
        }
        var ratio = (double)zoneIndex / Math.Max(1, zoneCount);
        return (int)Math.Round(from + ratio * (to - from));
    }

    private readonly record struct ZonalStatsRunRequest
    {
        public required IReadOnlyList<string> Arguments { get; init; }
        public required string Workspace { get; init; }
        public required TimeSpan ToolTimeout { get; init; }
        public required string OperationId { get; init; }
    }

    private async Task<(GdalCommandResult? Result, JobExecutionResult? Failure)> RunZonalStatsScriptAsync(
        ZonalStatsRunRequest request,
        CancellationToken cancellationToken)
    {
        using var infoTimeoutCts = new CancellationTokenSource(request.ToolTimeout);
        using var infoLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, infoTimeoutCts.Token);
        try
        {
            using var statsScope = GdalDriverAllowlistScope.Allow("GTiff");
            var infoResult = await runner.RunAsync("python3", request.Arguments, request.Workspace, infoLinked.Token).ConfigureAwait(false);
            return (infoResult, null);
        }
        catch (OperationCanceledException) when (infoTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Log.ToolTimedOut(logger, request.OperationId, request.ToolTimeout);
            return (null, JobExecutionResult.Failed($"Zonal statistics timed out after {request.ToolTimeout}."));
        }
    }

    private static string ZoneId(IFeature feature, int fallbackIndex)
    {
        if (feature.Attributes is { } attributes)
        {
            var value = ZoneIdAttributeNames
                .Where(name => attributes.Exists(name))
                .Select(name => attributes[name])
                .FirstOrDefault(candidate => candidate is not null);
            if (value is not null)
            {
                return value.ToString() ?? fallbackIndex.ToString(CultureInfo.InvariantCulture);
            }
        }
        return fallbackIndex.ToString(CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, double?> ExtractZoneStatistics(
        string statisticsJson,
        int band,
        HashSet<string> requested)
    {
        using var document = JsonDocument.Parse(statisticsJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("bands", out var bandsElement) || bandsElement.ValueKind != JsonValueKind.Array)
        {
            return EmptyStats(requested);
        }

        var target = bandsElement.EnumerateArray().FirstOrDefault(entry =>
            entry.TryGetProperty("band", out var bandIndex) && bandIndex.ValueKind == JsonValueKind.Number
            && bandIndex.TryGetInt32(out var parsedBand) && parsedBand == band);

        if (target.ValueKind == JsonValueKind.Undefined)
        {
            return EmptyStats(requested);
        }

        var stats = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        if (requested.Contains("min"))
        {
            stats["min"] = ReadNumber(target, "minimum");
        }
        if (requested.Contains("max"))
        {
            stats["max"] = ReadNumber(target, "maximum");
        }
        if (requested.Contains("mean"))
        {
            stats["mean"] = ReadNumber(target, "mean");
        }
        var stdDev = ReadNumber(target, "stdDev");
        if (requested.Contains("stddev"))
        {
            stats["stddev"] = stdDev;
        }
        if (requested.Contains("variance"))
        {
            stats["variance"] = stdDev.HasValue ? stdDev.Value * stdDev.Value : null;
        }

        // The bounded reader supplies an exact validCount, including zero for
        // all-nodata zones. Retain null for an incomplete statistics document.
        double? count = null;
        if (target.TryGetProperty("validCount", out var validCountElement) && validCountElement.ValueKind == JsonValueKind.Number
            && validCountElement.TryGetDouble(out var validCount))
        {
            count = validCount;
        }
        else if (target.TryGetProperty("validPercent", out var validPercentElement)
            && validPercentElement.ValueKind == JsonValueKind.Number
            && validPercentElement.TryGetDouble(out var validPercent) && double.IsFinite(validPercent))
        {
            // Cannot compute count without total pixel count; record percentage so callers can reconstitute it.
            stats["validPercent"] = validPercent;
        }
        if (requested.Contains("count"))
        {
            stats["count"] = count;
        }
        if (requested.Contains("sum"))
        {
            var mean = ReadNumber(target, "mean");
            stats["sum"] = ReadNumber(target, "sum")
                ?? ((mean.HasValue && count.HasValue) ? mean.Value * count.Value : null);
        }

        return stats;
    }

    private static Dictionary<string, double?> EmptyStats(HashSet<string> requested)
    {
        var stats = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in requested)
        {
            stats[name] = null;
        }
        return stats;
    }

    private static double? ReadNumber(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetDouble(out var value))
        {
            return value;
        }
        return null;
    }

    // Emit statistics in this stable order rather than HashSet iteration order so
    // a single zonal-statistics artifact diff against a reference run remains
    // stable across runs.
    private static readonly string[] StatisticOrder =
    [
        "count", "sum", "mean", "min", "max", "stddev", "variance"
    ];

    private static string BuildScalar(int band, HashSet<string> requested, List<ZonalRow> rows)
    {
        var orderedStatistics = StatisticOrder.Where(requested.Contains).ToArray();

        var writerOptions = new JsonWriterOptions { Indented = false };
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "raster.zonal-statistics");
            writer.WriteNumber("band", band);
            writer.WriteStartArray("statistics");
            foreach (var stat in orderedStatistics)
            {
                writer.WriteStringValue(stat);
            }
            writer.WriteEndArray();
            writer.WriteStartArray("zones");
            foreach (var row in rows)
            {
                writer.WriteStartObject();
                writer.WriteNumber("zoneIndex", row.ZoneIndex);
                writer.WriteString("zoneId", row.ZoneId);
                if (row.SkipReason is not null)
                {
                    writer.WriteString("skipped", row.SkipReason);
                }
                else
                {
                    foreach (var stat in orderedStatistics)
                    {
                        if (row.Statistics.TryGetValue(stat, out var value) && value is { } num && double.IsFinite(num))
                        {
                            writer.WriteNumber(stat, num);
                        }
                        else
                        {
                            writer.WriteNull(stat);
                        }
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static bool TryExtractGeoJsonCrsName(
        ReadOnlySpan<byte> geoJsonBytes,
        out string? crsName,
        out string error)
    {
        crsName = null;
        error = "";

        try
        {
            using var document = JsonDocument.Parse(geoJsonBytes.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("crs", out var crsElement)
                || crsElement.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (crsElement.ValueKind != JsonValueKind.Object
                || !crsElement.TryGetProperty("properties", out var propertiesElement)
                || propertiesElement.ValueKind != JsonValueKind.Object
                || !propertiesElement.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String)
            {
                return true;
            }

            // Reject control characters before trimming, which would silently drop a trailing newline.
            var untrimmedName = nameElement.GetString();
            if (untrimmedName is not null && untrimmedName.Any(char.IsControl))
            {
                error = "'zones' crs.properties.name contains control characters.";
                return false;
            }

            var rawName = untrimmedName?.Trim();
            if (string.IsNullOrEmpty(rawName))
            {
                return true;
            }

            if (TryNormalizeUrnEpsg(rawName, out var epsgToken))
            {
                crsName = epsgToken;
                return true;
            }

            // Reject URLs and file paths before GDAL parses the CRS.
            if (!GdalSrsToken.IsValid(rawName))
            {
                error = "'zones' crs.properties.name is not an accepted CRS token.";
                return false;
            }

            crsName = GdalSrsToken.Normalize(rawName);
            return true;
        }
        catch (JsonException)
        {
            error = "'zones' could not be parsed as valid JSON.";
            return false;
        }
    }

    private static bool TryNormalizeUrnEpsg(string rawName, out string normalized)
    {
        normalized = "";
        const string urnPrefix = "urn:ogc:def:crs:EPSG::";
        if (rawName.StartsWith(urnPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var code = rawName[urnPrefix.Length..];
            if (int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg) && epsg > 0)
            {
                normalized = $"EPSG:{epsg.ToString(CultureInfo.InvariantCulture)}";
                return true;
            }
        }

        if (string.Equals(rawName, "urn:ogc:def:crs:OGC:1.3:CRS84", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "OGC:CRS84";
            return true;
        }

        return false;
    }

    private sealed record ZonalRow(
        int ZoneIndex,
        string ZoneId,
        IReadOnlyDictionary<string, double?> Statistics,
        string? SkipReason)
    {
        public static ZonalRow Skipped(int zoneIndex, string zoneId, string reason)
            => new(zoneIndex, zoneId, EmptyDictionary, reason);

        private static readonly IReadOnlyDictionary<string, double?> EmptyDictionary =
            new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
    }

    internal static string? TryExtractGeoJsonCrsName(string geoJsonText, out int? srid)
    {
        srid = null;
        if (string.IsNullOrWhiteSpace(geoJsonText))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(geoJsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("crs", out var crsElement) &&
                crsElement.ValueKind == JsonValueKind.Object &&
                crsElement.TryGetProperty("properties", out var crsProps) &&
                crsProps.ValueKind == JsonValueKind.Object &&
                crsProps.TryGetProperty("name", out var crsNameElement) &&
                crsNameElement.ValueKind == JsonValueKind.String)
            {
                var name = crsNameElement.GetString()?.Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    if (TryParseSridFromCrsName(name, out var parsedSrid))
                    {
                        srid = parsedSrid;
                    }
                    return name;
                }
            }

            if (root.TryGetProperty("honua:spatialReference", out var honuaSr) &&
                honuaSr.ValueKind == JsonValueKind.Object)
            {
                if ((honuaSr.TryGetProperty("srid", out var sridProp) ||
                     honuaSr.TryGetProperty("wkid", out sridProp) ||
                     honuaSr.TryGetProperty("latestWkid", out sridProp)) &&
                    sridProp.ValueKind == JsonValueKind.Number &&
                    sridProp.TryGetInt32(out var honuaSrid) &&
                    honuaSrid > 0)
                {
                    srid = honuaSrid;
                    return $"EPSG:{honuaSrid.ToString(CultureInfo.InvariantCulture)}";
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static bool TryParseSridFromCrsName(string crsName, out int srid)
    {
        srid = 0;
        if (int.TryParse(crsName, NumberStyles.Integer, CultureInfo.InvariantCulture, out srid) && srid > 0)
        {
            return true;
        }

        var idx = crsName.LastIndexOfAny([':', '/']);
        if (idx >= 0 && idx + 1 < crsName.Length &&
            int.TryParse(crsName[(idx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out srid) &&
            srid > 0)
        {
            return true;
        }

        return false;
    }

    private static partial class Log
    {
        [LoggerMessage(9290, LogLevel.Warning,
            "GDAL zonal statistics executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9291, LogLevel.Warning,
            "GDAL zonal statistics executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9293, LogLevel.Error,
            "GDAL zonal statistics executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9294, LogLevel.Warning,
            "GDAL zonal statistics executor refused job {OperationId}: artifact size {ActualBytes} exceeds limit {MaxBytes}")]
        public static partial void ArtifactTooLarge(ILogger logger, string operationId, long actualBytes, long maxBytes);

        [LoggerMessage(9295, LogLevel.Information,
            "GDAL zonal statistics executor completed job {OperationId}: zones={ZoneCount}, bytes={Bytes}")]
        public static partial void OperationCompleted(ILogger logger, string operationId, int zoneCount, long bytes);

        [LoggerMessage(9296, LogLevel.Warning,
            "GDAL zonal statistics executor could not parse zones GeoJSON for job {OperationId}")]
        public static partial void ZonesParseFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9297, LogLevel.Warning,
            "GDAL zonal statistics executor could not parse statistics JSON for job {OperationId}, zone {ZoneIndex}")]
        public static partial void ZoneStatisticsParseFailed(
            ILogger logger,
            string operationId,
            int zoneIndex,
            Exception exception);
    }
}
