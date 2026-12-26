// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.Io.Export.Writers;
using Honua.Plugins.Abstractions;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Io.Export;

internal static partial class ExportEndpoints
{
    private const long AsyncThreshold = 50_000;

    public static void MapExportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/services/{serviceName}/layers/{serviceLayerIndex:int}/export")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Export")
            .WithDescription("Data export in traditional GIS formats")
            .RequireAdminAuthorization();

        _ = group.MapGet("", HandleExport)
            .WithName("ExportLayerData")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Export layer data as GeoJSON, Shapefile, GeoPackage, GeoParquet, or CSV");
    }

    private static async Task<IResult> HandleExport(
        string serviceName,
        int serviceLayerIndex,
        [FromQuery] string? format,
        [FromQuery] string? where,
        [FromQuery] string? bbox,
        [FromQuery] string? outFields,
        [FromQuery] int? outSR,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IFeatureReader featureReader,
        [FromServices] IStreamingFeatureStore streamingStore,
        [FromServices] ICrsRegistry crsRegistry,
        [FromServices] IFeatureOutputFormatRegistry pluginFormats,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var logger = httpContext.RequestServices.GetRequiredService<ILogger<ExportEndpointsLog>>();

        // Validate format. Built-in formats (csv/geojson/shapefile/gpkg/geoparquet/parquet) plus any
        // active, licensed plugin-contributed output format (ADR-0067) are accepted.
        var builtInFormat = BuiltInExportFormats.Resolve(format);
        var isBuiltInFormat = builtInFormat.HasValue;
        if (string.IsNullOrEmpty(format) || (!isBuiltInFormat && !pluginFormats.TryGetFormat(format, out _)))
        {
            ExportLog.FormatValidationFailed(logger, format ?? "(empty)");
            return InvalidRequest(DescribeInvalidFormat(format, pluginFormats));
        }

        // Validate service + layer against the Metadata v2 graph.
        var validation = await resourceValidator.ValidateServiceLayerV2Async(serviceName, serviceLayerIndex, cancellationToken);
        if (!validation.IsValid)
        {
            var statusCode = validation.ErrorCode == ResourceValidationError.NotFound
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status400BadRequest;

            return ProblemDetailsHelpers.CreateAdminProblem(
                statusCode,
                ProblemDetailsHelpers.GetTitle(statusCode),
                validation.ErrorMessage ?? "Resource not found");
        }

        var triple = validation.Resource;
        if (!IsExportLayerTenantVisible(httpContext, triple))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                "Resource not found");
        }

        if (await AuthorizeExportAccessAsync(httpContext, triple, cancellationToken).ConfigureAwait(false) is { } accessError)
        {
            return accessError;
        }

        if (triple.StorageLayerId is not { } storageLayerId)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Layer has no feature storage binding.");
        }

        using var layerScope = LayerDefinitionFilterScope.Push(triple.Publication);

        var resource = triple.Resource;
        var visibleResource = await CallerVisibleSchema.HideMaskedFieldsAsync(httpContext, resource, cancellationToken)
            .ConfigureAwait(false);
        var layerName = ResolveLayerName(resource, serviceLayerIndex);
        var geometryType = MapGeometryType(resource.ReadGeometryType());
        var layerSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;

        // Shapefile cannot handle mixed geometry types
        if (format.Equals("shapefile", StringComparison.OrdinalIgnoreCase)
            && geometryType is ExportGeometryType.GeometryCollection or ExportGeometryType.Mixed)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Shapefile format does not support mixed geometry types. Use GeoPackage or CSV instead.");
        }

        // Validate output CRS
        if (outSR.HasValue)
        {
            var supported = await crsRegistry.IsSridSupportedAsync(outSR.Value, cancellationToken);
            if (!supported)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    $"Unsupported output spatial reference: {outSR.Value}");
            }
        }

        using var activity = HonuaTelemetry.StartFeatureActivity(
            "export",
            HonuaTelemetry.Protocols.Admin,
            serviceLayerIndex.ToString(CultureInfo.InvariantCulture));
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceName);
        activity?.SetTag("honua.export.format", format);

        var sw = Stopwatch.StartNew();

        var selectedFields = ResolveOutputFields(visibleResource, outFields);
        var objectIdFieldName = ExportObjectIds.ResolveExportedFieldName(visibleResource, selectedFields);
        var outputSrid = outSR ?? builtInFormat switch
        {
            BuiltInExportFormat.GeoParquet => GeoParquetFeatureWriter.ResolveDefaultOutputSrid(layerSrid),
            BuiltInExportFormat.GeoJson => SpatialReference.WGS84.Wkid,
            _ => layerSrid
        };
        var requestedOutputSrid = outputSrid == layerSrid ? outSR : outputSrid;
        if (!TryBuildQuery(where, bbox, requestedOutputSrid, layerSrid, out var countQuery, out var queryError))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                queryError);
        }

        if (builtInFormat == BuiltInExportFormat.GeoParquet
            && GetGeoParquetCrsError(resource.Spatial, geometryType, outputSrid) is { } geoParquetCrsError)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                geoParquetCrsError);
        }

        var query = ApplyOutputFieldProjection(countQuery, selectedFields, outFields);
        if (await ExportLayerReader.ResolveReadersAsync(httpContext, triple, new(featureReader, streamingStore)) is not { } readers)
        {
            return InvalidRequest(ExportLayerReader.UnsupportedProviderMessage);
        }

        (featureReader, streamingStore) = readers;
        var count = await CountFeaturesAsync(featureReader,
            new(storageLayerId, countQuery, cancellationToken)
            {
                ServiceName = serviceName,
                ServiceLayerIndex = serviceLayerIndex,
            }, activity);

        activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, count);

        ExportLog.ExportRequested(logger, serviceName, serviceLayerIndex, format, count);

        // Async path for large exports. Restricted to built-in formats: the durable export-job
        // pipeline dispatches the built-in writers by format string, so a plugin-contributed format
        // is streamed synchronously below regardless of size. Plugin writers are
        // streaming (O(1) memory) like the built-ins, so this stays bounded.
        if (count > AsyncThreshold && isBuiltInFormat)
        {
            if (builtInFormat == BuiltInExportFormat.GeoJson && outputSrid != SpatialReference.WGS84.Wkid)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    ExportJobExecutor.GeoJsonCrsUnsupportedMessage);
            }

            var exportJobService = httpContext.RequestServices.GetService<IExportJobService>();
            if (exportJobService is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status503ServiceUnavailable,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                    "Export background service is not available.");
            }

            // Cloud storage is required for async exports — the scratch directory is cleaned up
            // after processing, so without cloud storage the output file would be lost.
            var cloudStorage = httpContext.RequestServices.GetService<ICloudFileStorage>();
            if (cloudStorage is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status503ServiceUnavailable,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                    "Large exports require cloud storage to be configured. Configure a cloud storage provider or reduce the export scope.");
            }

            var jobId = Guid.NewGuid().ToString("N");
            var submitter = JobSecurityContextCapture.Capture(
                httpContext.User,
                httpContext.RequestServices.GetRequiredService<IOptions<RbacOptions>>().Value,
                httpContext.RequestServices.GetService<ITenantContext>());
            var job = new ExportJob(jobId, serviceName, storageLayerId, layerName, format,
                query, selectedFields, outputSrid, count, geometryType, submitter)
            {
                ServiceLayerIndex = serviceLayerIndex,
                StorageBindingId = ExportLayerReader.ResolveStorageBindingId(triple),
                ObjectIdFieldName = objectIdFieldName,
                GeoParquetSpatial = builtInFormat == BuiltInExportFormat.GeoParquet ? resource.Spatial : null,
                HasGeodesicGeometry = resource.HasGeodesicGeometry(),
                SubmitterHasPlatformAdminAuthority = HasCrossTenantAdminAuthority(httpContext)
            };

            try
            {
                await exportJobService.StartAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (
                string.Equals(ex.Message, ExportJobService.DurableQueueUnavailableMessage, StringComparison.Ordinal)
                || string.Equals(ex.Message, ExportJobService.QueueFullMessage, StringComparison.Ordinal))
            {
                HonuaTelemetry.RecordException(activity, ex);
                HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
                SetRetryableUnavailableHeaders(httpContext, ExceptionMapper.DatabaseUnavailableRetryAfterSeconds);
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status503ServiceUnavailable,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                    ex.Message);
            }
            catch (Exception ex)
            {
                HonuaTelemetry.RecordException(activity, ex);
                HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
                throw;
            }

            ExportLog.AsyncExportQueued(logger, jobId, serviceName, serviceLayerIndex, format, count);
            HonuaTelemetry.SetSuccess(activity, ToTelemetryFeatureCount(count));
            HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);

            var response = new ExportAcceptedResponse
            {
                OperationId = jobId,
                Message = "Export queued for background processing.",
                TotalFeatures = count,
                StatusUrl = $"/api/v1/admin/operations/{jobId}"
            };

            return Results.Json(response, ExportJsonContext.Default.ExportAcceptedResponse,
                statusCode: StatusCodes.Status202Accepted);
        }

        // Sync path — stream directly
        try
        {
            await using var features = await ExportFeatureStream.ReadFirstRowAsync(
                ExportObjectIds.Fill(
                    streamingStore.StreamFeaturesAsync(
                        storageLayerId,
                        query with { StatementBudget = JobTimeoutPolicy.LongRunning.MaxDuration },
                        cancellationToken),
                    objectIdFieldName),
                cancellationToken).ConfigureAwait(false);

            // CSV and GeoJSON are dispatched through the IFeatureOutputFormat contract: the built-in
            // writers implement the same seam a plugin format does, keeping the extension point
            // load-bearing. Shapefile/GeoPackage keep their bespoke (CRS/.prj, temp-file) handling.
            // A non-built-in token resolves to a licensed plugin format.
            if (!isBuiltInFormat && pluginFormats.TryGetFormat(format, out var pluginFormat) && pluginFormat is not null)
            {
                return await WriteFeatureFormatResponseAsync(
                    httpContext, pluginFormat, features, selectedFields, serviceName, serviceLayerIndex, layerName,
                    outputSrid, logger, sw, activity);
            }

            return builtInFormat switch
            {
                BuiltInExportFormat.Csv => await WriteFeatureFormatResponseAsync(httpContext, CsvOutputFormat.Instance, features, selectedFields,
                    serviceName, serviceLayerIndex, layerName, outputSrid, logger, sw, activity),
                BuiltInExportFormat.GeoJson => await WriteFeatureFormatResponseAsync(httpContext, GeoJsonOutputFormat.Instance, features, selectedFields,
                    serviceName, serviceLayerIndex, layerName, outputSrid, logger, sw, activity),
                BuiltInExportFormat.Shapefile => await WriteShapefileResponseAsync(httpContext, features, selectedFields, serviceLayerIndex, layerName, geometryType, outputSrid,
                    crsRegistry, serviceName, logger, sw, activity, cancellationToken),
                BuiltInExportFormat.GeoPackage => await WriteGeoPackageResponseAsync(httpContext, features, selectedFields, serviceLayerIndex, layerName, geometryType, outputSrid,
                    crsRegistry, serviceName, logger, sw, activity, cancellationToken),
                BuiltInExportFormat.GeoParquet => await WriteGeoParquetResponseAsync(
                    httpContext, features,
                    new GeoParquetResponseRequest
                    {
                        ServiceName = serviceName,
                        ServiceLayerIndex = serviceLayerIndex,
                        Stopwatch = sw,
                        Activity = activity,
                        CancellationToken = cancellationToken,
                        Export = new GeoParquetExportRequest
                        {
                            LayerName = layerName,
                            Fields = selectedFields,
                            GeometryType = geometryType,
                            OutputSrid = outputSrid,
                            SourceSpatial = resource.Spatial,
                            HasGeodesicGeometry = resource.HasGeodesicGeometry(),
                            Limits = httpContext.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value ?? new LimitsOptions(),
                            Logger = logger,
                            Version = BuiltInExportFormats.GeoParquetVersion(format)
                        }
                    }),
                _ => ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    $"Unsupported format: {format}")
            };
        }
        catch (Exception ex)
        {
            ExportLog.ExportFailed(logger, serviceName, serviceLayerIndex, format, ex);
            HonuaTelemetry.RecordException(activity, ex);
            HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
            throw;
        }
    }

    private static IResult InvalidRequest(string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail);

    private static string DescribeInvalidFormat(string? format, IFeatureOutputFormatRegistry pluginFormats)
    {
        var advertised = pluginFormats.AdvertisedFormats.Count > 0
            ? ", " + string.Join(", ", pluginFormats.AdvertisedFormats.Select(f => f.FormatId))
            : string.Empty;
        return $"Invalid export format '{format}'. Valid formats: csv, geojson, shapefile, gpkg, geoparquet, {BuiltInExportFormats.GeoParquet11Token}{advertised}";
    }

    private static async Task<IResult> WriteFeatureFormatResponseAsync(
        HttpContext httpContext,
        IFeatureOutputFormat format,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        string serviceName,
        int serviceLayerIndex,
        string layerName,
        int outputSrid,
        ILogger logger,
        Stopwatch sw,
        Activity? activity)
    {
        var response = httpContext.Response;
        ApplyFeatureFormatHeaders(response, format, outputSrid);
        response.Headers.ContentDisposition = AttachmentContentDisposition.Create(
            $"{SanitizeExportFilename(serviceName, layerName)}.{format.FileExtension}");
        response.StatusCode = StatusCodes.Status200OK;

        var outputFields = ImmutableArray.CreateBuilder<FeatureOutputField>(fields.Length);
        foreach (var field in fields)
        {
            outputFields.Add(new FeatureOutputField(field.Name, field.Type.ToString(), field.Nullable));
        }

        var context = new FeatureOutputFormatContext(
            serviceName, serviceLayerIndex, layerName, outputFields.MoveToImmutable(), outputSrid);

        var rowCount = await format.WriteAsync(features, context, response.Body, httpContext.RequestAborted)
            .ConfigureAwait(false);

        ExportLog.ExportCompleted(logger, serviceName, serviceLayerIndex, format.FormatId, rowCount, sw.Elapsed.TotalMilliseconds);
        HonuaTelemetry.SetSuccess(activity, ToTelemetryFeatureCount(rowCount));
        HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
        return Results.Empty;
    }

    private static void ApplyFeatureFormatHeaders(HttpResponse response, IFeatureOutputFormat format, int outputSrid)
    {
        response.ContentType = format.MediaType;
        if (string.Equals(format.FormatId, GeoJsonOutputFormat.Instance.FormatId, StringComparison.OrdinalIgnoreCase))
        {
            response.Headers["Content-Crs"] = GeoParquetFeatureWriter.FormatContentCrsHeader(outputSrid);
        }
    }

    private static async Task<IResult> WriteShapefileResponseAsync(
        HttpContext httpContext,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        int serviceLayerIndex,
        string layerName,
        ExportGeometryType geometryType,
        int outputSrid,
        ICrsRegistry crsRegistry,
        string serviceName,
        ILogger logger,
        Stopwatch sw,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        // Resolve CRS WKT for .prj file from PostGIS spatial_ref_sys
        var prjWkt = (await crsRegistry.ResolveBySridAsync(outputSrid, cancellationToken))?.Wkt;
        var response = httpContext.Response;
        response.ContentType = "application/zip";
        response.Headers.ContentDisposition = AttachmentContentDisposition.Create($"{SanitizeExportFilename(serviceName, layerName)}.zip");
        response.StatusCode = StatusCodes.Status200OK;

        ShapefileWriteResult result;
        try
        {
            result = await ShapefileExportWriter.WriteAsync(
                response.Body, features, fields, geometryType,
                prjWkt, logger, cancellationToken);
        }
        catch (ShapefileExportRefusedException refused)
        {
            return RefuseShapefile(response, refused, logger);
        }

        ExportLog.ExportCompleted(logger, serviceName, serviceLayerIndex, "shapefile", result.WrittenCount,
            sw.Elapsed.TotalMilliseconds);
        HonuaTelemetry.SetSuccess(activity, ToTelemetryFeatureCount(result.WrittenCount));
        HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
        return Results.Empty;
    }

    private static IResult RefuseShapefile(HttpResponse response, ShapefileExportRefusedException refused, ILogger logger)
    {
        ExportLog.ShapefileExportRefused(logger, refused.Message, refused);
        response.Headers.ContentDisposition = default;
        return ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            refused.Message);
    }

    private static async Task<IResult> WriteGeoPackageResponseAsync(
        HttpContext httpContext,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        int serviceLayerIndex,
        string layerName,
        ExportGeometryType geometryType,
        int outputSrid,
        ICrsRegistry crsRegistry,
        string serviceName,
        ILogger logger,
        Stopwatch sw,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        // Resolve CRS info for GeoPackage metadata
        string? srsName = null;
        string? srsWkt = null;
        var crs = await crsRegistry.ResolveBySridAsync(outputSrid, cancellationToken);
        if (crs.HasValue)
        {
            srsName = $"EPSG:{outputSrid}";
            srsWkt = crs.Value.Wkt;
        }

        // "honua-export" is a compile-time relative literal and Guid.NewGuid().ToString("N")
        // is a fixed-format hex string (no separators, never rooted), so this combine cannot
        // silently drop Path.GetTempPath().
        var scratchDir = Path.Join(Path.GetTempPath(), "honua-export", Guid.NewGuid().ToString("N"));
        ExportScratch.Create(scratchDir);
        // SanitizeExportFilename strips path separators, drive/colon characters, and
        // traversal segments (FileUploadSecurity.SanitizeFileName), so the combined
        // segment cannot be rooted and cannot escape scratchDir.
        var gpkgPath = Path.Join(scratchDir, $"{SanitizeExportFilename(serviceName, layerName)}.gpkg");

        try
        {
            var written = await GeoPackageExportWriter.WriteAsync(
                gpkgPath, features, fields, geometryType,
                outputSrid, srsName, srsWkt, cancellationToken);
            var featureCount = written.WrittenCount;
            written.OutOfRange.LogIfAny(logger, "GeoPackage");

            var response = httpContext.Response;
            response.ContentType = "application/geopackage+sqlite3";
            response.Headers.ContentDisposition = AttachmentContentDisposition.Create($"{SanitizeExportFilename(serviceName, layerName)}.gpkg");
            response.StatusCode = StatusCodes.Status200OK;

            await using var fileStream = File.OpenRead(gpkgPath);
            await fileStream.CopyToAsync(response.Body, cancellationToken);

            ExportLog.ExportCompleted(logger, serviceName, serviceLayerIndex, "gpkg", featureCount,
                sw.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, ToTelemetryFeatureCount(featureCount));
            HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
            return Results.Empty;
        }
        finally
        {
            // Intentionally generic: best-effort scratch-directory cleanup that must not
            // mask the write/response result above it; log and move on.
            try { Directory.Delete(scratchDir, recursive: true); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExportLog.ScratchDirectoryCleanupFailed(logger, scratchDir, ex);
            }
        }
    }

    private static string? GetGeoParquetCrsError(
        MetadataV2ObjectSpatial? spatial, ExportGeometryType geometryType, int outputSrid)
    {
        try
        {
            _ = GeoParquetFeatureWriter.ResolveGeoParquetCrsProjJson(
                geometryType != ExportGeometryType.None, outputSrid);
            return geometryType != ExportGeometryType.None
                && spatial?.StorageCrsCoordinateEpoch is { } epoch
                && (!double.IsFinite(epoch) || spatial.StorageCrs?.ResolveSrid() != outputSrid)
                ? GeoParquetFeatureWriter.CoordinateEpochOutputUnsupportedMessage
                : null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    private sealed record GeoParquetResponseRequest
    {
        public required string ServiceName { get; init; }
        public required int ServiceLayerIndex { get; init; }
        public required Stopwatch Stopwatch { get; init; }
        public Activity? Activity { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public required GeoParquetExportRequest Export { get; init; }
    }

    private static async Task<IResult> WriteGeoParquetResponseAsync(
        HttpContext httpContext,
        IAsyncEnumerable<Feature> features,
        GeoParquetResponseRequest request)
    {
        var serviceName = request.ServiceName;
        var serviceLayerIndex = request.ServiceLayerIndex;
        var sw = request.Stopwatch;
        var activity = request.Activity;
        var export = request.Export;
        var cancellationToken = request.CancellationToken;
        var layerName = export.LayerName;
        var logger = export.Logger;
        try
        {
            var (payload, writtenCount) = await GeoParquetExportWriter.EncodeStreamAsync(
                features, export, cancellationToken).ConfigureAwait(false);

            await using (payload.ConfigureAwait(false))
            {
                var response = httpContext.Response;
                response.ContentType = GeoParquetFeatureWriter.ContentType;
                response.Headers["Content-Crs"] = GeoParquetFeatureWriter.FormatContentCrsHeader(export.OutputSrid);
                response.Headers.ContentDisposition = AttachmentContentDisposition.Create(
                    $"{SanitizeExportFilename(serviceName, layerName)}.parquet");
                if (payload.CanSeek)
                {
                    response.ContentLength = payload.Length;
                }

                response.StatusCode = StatusCodes.Status200OK;
                await payload.CopyToAsync(response.Body, 64 * 1024, cancellationToken).ConfigureAwait(false);
            }

            ExportLog.ExportCompleted(logger, serviceName, serviceLayerIndex, "geoparquet", writtenCount,
                sw.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, ToTelemetryFeatureCount(writtenCount));
            HonuaTelemetry.CategorizeLatency(activity, sw.Elapsed.TotalMilliseconds);
            return Results.Empty;
        }
        catch (GeoParquetLimitExceededException) when (!httpContext.Response.HasStarted)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status413PayloadTooLarge,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status413PayloadTooLarge),
                GeoParquetLimitExceededException.ClientMessage);
        }
        catch (ServiceUnavailableException ex) when (!httpContext.Response.HasStarted)
        {
            SetRetryableUnavailableHeaders(httpContext, ex.RetryAfterSeconds);

            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status503ServiceUnavailable,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                ex.Message);
        }
    }

    internal static void SetRetryableUnavailableHeaders(HttpContext httpContext, int? retryAfterSeconds)
    {
        httpContext.Response.Headers["Honua-Retryable"] = "true";
        if (retryAfterSeconds is > 0)
        {
            httpContext.Response.Headers.RetryAfter = retryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static bool TryBuildQuery(
        string? where,
        string? bbox,
        int? outSR,
        int layerSrid,
        out FeatureQuery query,
        out string error)
    {
        query = new FeatureQuery
        {
            Where = where,
            OutputSrid = outSR,
            SpatialReferenceSrid = layerSrid
        };
        error = string.Empty;

        // Parse bbox
        if (!string.IsNullOrEmpty(bbox))
        {
            var parts = bbox.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var xmin)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ymin)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var xmax)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var ymax)
                && double.IsFinite(xmin)
                && double.IsFinite(ymin)
                && double.IsFinite(xmax)
                && double.IsFinite(ymax)
                && xmin < xmax
                && ymin < ymax)
            {
                var envelope = new NetTopologySuite.Geometries.GeometryFactory()
                    .ToGeometry(new NetTopologySuite.Geometries.Envelope(xmin, xmax, ymin, ymax));

                query = query with
                {
                    SpatialFilter = SpatialFilter.Create(
                        new GeometryWkbWriter().Write(envelope),
                        SpatialRelationship.Intersects,
                        layerSrid)
                };

                return true;
            }

            error = "Invalid bbox parameter. Expected format: xmin,ymin,xmax,ymax with finite coordinates where xmin < xmax and ymin < ymax.";
            return false;
        }

        return true;
    }

    private static int ToTelemetryFeatureCount(long featureCount)
        => featureCount > int.MaxValue ? int.MaxValue : (int)Math.Max(featureCount, 0);

    internal static string SanitizeExportFilename(string serviceName, string layerName)
        => FileUploadSecurity.SanitizeFileName($"{serviceName}_{layerName}");

    private static string ResolveLayerName(MetadataV2Object resource, int serviceLayerIndex)
        => string.IsNullOrWhiteSpace(resource.Metadata.Name)
            ? $"layer-{serviceLayerIndex.ToString(CultureInfo.InvariantCulture)}"
            : resource.Metadata.Name;

    private static bool HasCrossTenantAdminAuthority(HttpContext httpContext)
    {
        var tenantOptions = httpContext.RequestServices?.GetService<IOptions<TenantContextOptions>>()?.Value;
        return PlatformAdminAuthorization.IsAuthorized(httpContext.User, tenantOptions);
    }

    private static bool IsExportLayerTenantVisible(HttpContext httpContext, MetadataV2ServiceLayerTriple triple)
    {
        if (!ServiceResourceValidationHelpers.IsAdminServiceTenantVisible(httpContext, triple.Service)
            || !ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(httpContext, triple.Snapshot, triple.Resource))
        {
            return false;
        }

        return HasCrossTenantAdminAuthority(httpContext)
            || TenantScopeHelpers.IsPublicationVisible(httpContext, triple.Publication, triple.Resource, triple.Service);
    }

    private static async Task<IResult?> AuthorizeExportAccessAsync(
        HttpContext httpContext,
        MetadataV2ServiceLayerTriple triple,
        CancellationToken cancellationToken)
    {
        if (httpContext.RequestServices.GetService<IAccessPolicyEvaluator>() is null)
        {
            return null;
        }

        var hasCrossTenantAccess = HasCrossTenantAdminAuthority(httpContext);
        var decision = await AccessPolicyHelpers.EvaluateResourceAccessCoreAsync(
            httpContext.RequestServices,
            httpContext.User,
            TenantScopeHelpers.ResolveRequestTenantId(httpContext),
            applyTenantScope: !hasCrossTenantAccess,
            triple.Resource,
            triple.Service,
            AuthorizationOperation.Export,
            cancellationToken,
            requestCache: httpContext.Items).ConfigureAwait(false);
        return AccessPolicyHelpers.CreateAccessDeniedResult(httpContext, decision);
    }

    private static ExportField[] ResolveOutputFields(MetadataV2Object resource, string? outFields)
    {
        var attributeFields = resource.VisibleSchemaFields()
            .Where(static field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Select(static field => new ExportField(field.Name, MapFieldType(field.Type), field.Nullable))
            .ToArray();

        if (string.IsNullOrEmpty(outFields) || outFields == "*")
            return attributeFields;

        var requested = new HashSet<string>(
            outFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        return attributeFields.Where(f => requested.Contains(f.Name)).ToArray();
    }

    private static FeatureQuery ApplyOutputFieldProjection(
        FeatureQuery query,
        ExportField[] selectedFields,
        string? outFields)
    {
        if (string.IsNullOrWhiteSpace(outFields) || string.Equals(outFields, "*", StringComparison.Ordinal))
        {
            return query;
        }

        return query with
        {
            OutFields = selectedFields.Select(field => field.Name).ToImmutableArray()
        };
    }

    private static ExportGeometryType MapGeometryType(MetadataV2GeometryType geometryType) => geometryType switch
    {
        MetadataV2GeometryType.Point => ExportGeometryType.Point,
        MetadataV2GeometryType.MultiPoint => ExportGeometryType.MultiPoint,
        MetadataV2GeometryType.LineString => ExportGeometryType.LineString,
        MetadataV2GeometryType.MultiLineString => ExportGeometryType.MultiLineString,
        MetadataV2GeometryType.Polygon => ExportGeometryType.Polygon,
        MetadataV2GeometryType.MultiPolygon => ExportGeometryType.MultiPolygon,
        MetadataV2GeometryType.GeometryCollection => ExportGeometryType.GeometryCollection,
        MetadataV2GeometryType.Mixed => ExportGeometryType.Mixed,
        _ => ExportGeometryType.None
    };

    internal static ExportFieldType MapFieldType(MetadataV2FieldType fieldType) => fieldType switch
    {
        MetadataV2FieldType.String => ExportFieldType.String,
        MetadataV2FieldType.Integer => ExportFieldType.Integer,
        MetadataV2FieldType.BigInteger => ExportFieldType.BigInteger,
        MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => ExportFieldType.Double,
        MetadataV2FieldType.Float => ExportFieldType.Float,
        MetadataV2FieldType.Boolean => ExportFieldType.Boolean,
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => ExportFieldType.DateTime,
        MetadataV2FieldType.Date => ExportFieldType.Date,
        MetadataV2FieldType.Time => ExportFieldType.Time,
        MetadataV2FieldType.Json => ExportFieldType.Json,
        MetadataV2FieldType.Binary => ExportFieldType.Binary,
        MetadataV2FieldType.Uuid => ExportFieldType.Uuid,
        _ => ExportFieldType.Unknown
    };
}

internal sealed record ExportJob(
    string JobId,
    string ServiceName,
    int StorageLayerId,
    string LayerName,
    string Format,
    FeatureQuery Query,
    ExportField[] Fields,
    int OutputSrid,
    long TotalFeatures,
    ExportGeometryType GeometryType,
    JobSecurityContext? Submitter = null)
{
    public required int ServiceLayerIndex { get; init; }
    public string? StorageBindingId { get; init; }
    public string? ObjectIdFieldName { get; init; }
    public MetadataV2ObjectSpatial? GeoParquetSpatial { get; init; }
    public bool HasGeodesicGeometry { get; init; }
    public bool SubmitterHasPlatformAdminAuthority { get; init; }
}
