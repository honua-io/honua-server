// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Infrastructure.Hosting;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Honua.Core.Features.Security;

namespace Honua.Import.FileImport;

// Note: the broad `catch (Exception ex)` clauses below are intentional. This surface parses
// untrusted, caller-supplied files/URLs; each catch logs the full exception via Log.* and
// returns a generic, client-safe error message/status rather than leaking parser internals.
internal static partial class ImportEndpoints
{
    private const string InvalidMultipartImportRequestMessage = "Multipart import request is invalid.";
    private static readonly string[] NonGetMethods =
    [
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Delete,
        HttpMethods.Patch
    ];
    private static readonly string[] NonPostMethods =
    [
        HttpMethods.Get,
        HttpMethods.Put,
        HttpMethods.Delete,
        HttpMethods.Patch
    ];
    internal sealed class ImportEndpointsLog;

    public static void MapImportEndpoints(
        this WebApplication app,
        IReadOnlyList<IAdminHttpOperationDefinition> operationDefinitions)
    {
        ArgumentNullException.ThrowIfNull(operationDefinitions);
        var definitions = operationDefinitions.ToDictionary(static item => item.OperationId, StringComparer.Ordinal);

        // Primary v1 routes at /api/v1/admin/import with formal versioning
        var v1Group = app.MapGroup("/api/v{version:apiVersion}/admin/import")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Import")
            .RequireAdminAuthorization();

        MapImportPreviewRoutes(v1Group, definitions);
        MapImportUploadRoutes(v1Group, definitions);
        MapImportJobAndStatusRoutes(v1Group, definitions);
        ImportReportEndpoints.MapImportReportRoutes(v1Group);
        MapCoordinateSystemRoutes(app);

        MapCompatibilityImportRoutes(app);
    }

    private static AdminOperationRouteBinding BindImportOperation(
        Dictionary<string, IAdminHttpOperationDefinition> definitions,
        string operationId) =>
        definitions.TryGetValue(operationId, out var definition)
            ? AdminHttpOperationBinding.ForDefinition(definition, "/import")
            : throw new InvalidOperationException($"Import operation '{operationId}' is missing from the admin operation catalog.");

    private static void MapImportPreviewRoutes(
        IEndpointRouteBuilder group,
        Dictionary<string, IAdminHttpOperationDefinition> definitions)
    {
        var formats = BindImportOperation(definitions, "admin.import.formats");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(formats.RoutePattern, formats.Methods, HandleGetSupportedFormats), formats.Definition)
            .WithSummary("Get supported geospatial file formats");
        _ = group.MapMethods(formats.RoutePattern, NonGetMethods, HandleGetMethodNotAllowed)
            .WithName("GetSupportedFileFormatsV1MethodNotAllowed")
            .WithSummary("Get supported geospatial file formats method not allowed");

        var preview = BindImportOperation(definitions, "admin.import.preview");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(preview.RoutePattern, preview.Methods, HandlePreviewFile), preview.Definition)
            .WithSummary("Preview geospatial file contents")
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .DisableAntiforgery();
        _ = group.MapMethods(preview.RoutePattern, NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("PreviewFileV1MethodNotAllowed")
            .WithSummary("Preview geospatial file contents method not allowed");

        var previewUrl = BindImportOperation(definitions, "admin.import.preview-url");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(previewUrl.RoutePattern, previewUrl.Methods, HandlePreviewFileFromUrl), previewUrl.Definition)
            .WithSummary("Preview geospatial file contents from a public object URL");
        _ = group.MapMethods(previewUrl.RoutePattern, NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("PreviewFileFromUrlV1MethodNotAllowed")
            .WithSummary("Preview geospatial file contents from a public object URL method not allowed");
    }

    private static void MapImportUploadRoutes(
        IEndpointRouteBuilder group,
        Dictionary<string, IAdminHttpOperationDefinition> definitions)
    {
        var upload = BindImportOperation(definitions, "admin.import.upload");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(upload.RoutePattern, upload.Methods, HandleImportFile), upload.Definition)
            .WithSummary("Import geospatial file to PostgreSQL using streamed multipart ingest")
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .DisableAntiforgery();
        _ = group.MapMethods(upload.RoutePattern, NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("ImportFileV1MethodNotAllowed")
            .WithSummary("Import geospatial file to PostgreSQL using streamed multipart ingest method not allowed");

        var uploadUrl = BindImportOperation(definitions, "admin.import.upload-url");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(uploadUrl.RoutePattern, uploadUrl.Methods, HandleImportFileFromUrl), uploadUrl.Definition)
            .WithMetadata(new UrlImportOperationMetadata())
            .WithSummary("Import geospatial data from a public object URL");
        _ = group.MapMethods(uploadUrl.RoutePattern, NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("ImportFileFromUrlV1MethodNotAllowed")
            .WithSummary("Import geospatial data from a public object URL method not allowed");

        var uploadObject = BindImportOperation(definitions, "admin.import.upload-object");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(uploadObject.RoutePattern, uploadObject.Methods, HandleIdempotentImportFileFromObjectStore), uploadObject.Definition)
            .WithSummary("Import geospatial data from an allow-listed s3 object using the host identity")
            .RequirePlatformAdminAuthorization();
        _ = group.MapMethods(uploadObject.RoutePattern, NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("ImportFileFromObjectStoreV1MethodNotAllowed")
            .WithSummary("Import geospatial data from an allow-listed s3 object method not allowed")
            .RequirePlatformAdminAuthorization();
    }

    private static void MapImportJobAndStatusRoutes(
        IEndpointRouteBuilder group,
        Dictionary<string, IAdminHttpOperationDefinition> definitions)
    {
        var uploadProgress = BindImportOperation(definitions, "admin.import.uploads.progress");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(uploadProgress.RoutePattern, uploadProgress.Methods, HandleGetUploadProgress), uploadProgress.Definition)
            .WithSummary("Get the progress of a file upload operation");
        _ = group.MapMethods(uploadProgress.RoutePattern, NonGetMethods, HandleGetMethodNotAllowed)
            .WithName("GetUploadProgressV1MethodNotAllowed")
            .WithSummary("Get the progress of a file upload operation method not allowed");

        _ = group.MapMethods("/uploads/{uploadId}/cancel", [HttpMethods.Post], HandleCancelUpload)
            .WithName("CancelUploadV1")
            .WithSummary("Cancel a running file upload operation")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
        _ = group.MapMethods("/uploads/{uploadId}/cancel", NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("CancelUploadV1MethodNotAllowed")
            .WithSummary("Cancel a running file upload operation method not allowed");

        _ = group.MapMethods("/uploads", [HttpMethods.Get], HandleGetActiveUploads)
            .WithName("GetActiveUploadsV1")
            .WithSummary("Get all active file upload operations")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));
        _ = group.MapMethods("/uploads", NonGetMethods, HandleGetMethodNotAllowed)
            .WithName("GetActiveUploadsV1MethodNotAllowed")
            .WithSummary("Get all active file upload operations method not allowed");

        var listJobs = BindImportOperation(definitions, "admin.import.jobs.list");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(listJobs.RoutePattern, listJobs.Methods, HandleGetActiveJobs), listJobs.Definition)
            .WithSummary("Get all active import jobs");
        _ = group.MapMethods(listJobs.RoutePattern, NonGetMethods, HandleGetMethodNotAllowed)
            .WithName("GetActiveImportJobsV1MethodNotAllowed")
            .WithSummary("Get all active import jobs method not allowed");

        var getJob = BindImportOperation(definitions, "admin.import.jobs.get");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(getJob.RoutePattern, getJob.Methods, HandleGetImportJobStatus), getJob.Definition)
            .WithSummary("Get the status of an import job");
        _ = group.MapMethods(getJob.RoutePattern, NonGetMethods, HandleGetMethodNotAllowed)
            .WithName("GetImportJobStatusV1MethodNotAllowed")
            .WithSummary("Get the status of an import job method not allowed");

        var cancelJob = BindImportOperation(definitions, "admin.import.jobs.cancel");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(cancelJob.RoutePattern, cancelJob.Methods, HandleCancelImportJob), cancelJob.Definition)
            .WithSummary("Cancel a running import job");
        _ = group.MapMethods(cancelJob.RoutePattern, NonPostMethods, HandlePostMethodNotAllowed)
            .WithName("CancelImportJobV1MethodNotAllowed")
            .WithSummary("Cancel a running import job method not allowed");

        var limits = BindImportOperation(definitions, "admin.import.limits");
        _ = AdminHttpOperationBinding.ApplyOperationMetadata(
            group.MapMethods(limits.RoutePattern, limits.Methods, HandleGetLimits), limits.Definition)
            .WithSummary("Get current import configuration limits");
        _ = group.MapMethods(limits.RoutePattern, NonGetMethods, HandleGetMethodNotAllowed)
            .WithName("GetImportLimitsV1MethodNotAllowed")
            .WithSummary("Get current import configuration limits method not allowed");
    }

    private static async Task HandleGetSupportedFormats(HttpContext context)
    {
        IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
        string[] extensions = importService.GetSupportedExtensions();
        var formatDescriptions = new Dictionary<string, string>
        {
            [".geojson"] = "GeoJSON - Web-standard JSON format",
            [".json"] = "JSON - May contain GeoJSON data",
            [".esrijson"] = "Esri JSON - ArcGIS feature set (attributes + Esri geometry)",
            [".wkb"] = "WKB - Well-Known Binary geometry (one or more concatenated geometries)",
            [".zip"] = "Zipped Shapefile - contains .shp/.dbf/.shx/.prj components",
            [".gpkg"] = "GeoPackage - OGC SQLite-based format",
            [".gpx"] = "GPX - GPS Exchange format",
            [".kml"] = "KML - Keyhole Markup Language (Google Earth)",
            [".kmz"] = "KMZ - Compressed KML format",
            [".wkt"] = "WKT - Well-Known Text format",
            [".csv"] = "CSV - Comma-separated values with lon/lat or WKT geometry columns",
            [".tsv"] = "TSV - Tab-separated values, read as CSV",
            [".txt"] = "Delimited text (Excel Text export), read as CSV",
            [".fgb"] = "FlatGeobuf - Compact binary geospatial format",
            [".gdb.zip"] = "Zipped File Geodatabase - compressed .gdb archive",
            [".parquet"] = "GeoParquet - Apache Parquet with WKB geometry encoding",
            [".geoparquet"] = "GeoParquet - Apache Parquet with WKB geometry encoding"
        };

        var response = new FileFormatsResponse
        {
            SupportedExtensions = extensions,
            FormatDescriptions = formatDescriptions.Where(kv => extensions.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value)
        };

        IResult result = Results.Json(response, ImportJsonContext.Default.FileFormatsResponse);
        await result.ExecuteAsync(context);
    }

    private static string? PreviewField(IFormCollection form, string name)
        => form[name].ToString() is var value && string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task HandlePreviewFile(HttpContext context)
    {
        IFormCollection? form = await TryReadPreviewFormAsync(context, context.RequestAborted);
        if (form == null)
        {
            return;
        }

        using var previewBudget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var previewTimeout = ResolveRequestTimeout(context.RequestServices);
        previewBudget.CancelAfter(previewTimeout);
        CancellationToken cancellationToken = previewBudget.Token;

        IFormFile? file = GetFormFile(form, "file", "File");
        if (file == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "File is empty", StatusCodes.Status400BadRequest);
            return;
        }

        if (await FindPreviewFileProblemAsync(context.RequestServices, file, cancellationToken) is { } problem)
        {
            await AdminResponseWriter.WriteErrorAsync(context, problem.Message, problem.StatusCode);
            return;
        }

        IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
        var safeFileName = FileUploadSecurity.SanitizeFileName(file.FileName);
        try
        {
            using Stream stream = file.OpenReadStream();
            FilePreview preview = await importService.PreviewFileAsync(
                new FilePreviewRequest(stream, safeFileName)
                {
                    SourceLayer = PreviewField(form, "SourceLayer"),
                    CsvOptions = PreviewCsvOptions(form),
                },
                cancellationToken);
            preview = await EnrichPreviewCoordinateSystemAsync(context, preview, cancellationToken);
            IResult result = Results.Json(preview, ImportJsonContext.Default.FilePreview);
            await result.ExecuteAsync(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                $"The preview did not finish within {previewTimeout.TotalSeconds:N0} seconds of receiving the file.",
                StatusCodes.Status408RequestTimeout);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException or JsonException or CsvImportOptionsException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.PreviewFailed(logger, file.FileName, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to preview file", StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: top-level endpoint boundary after the specific
        // format/validation cases above; any remaining unexpected failure maps to a
        // generic 500 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.PreviewFailed(logger, file.FileName, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to preview file", StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task HandleImportFile(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePostMethodNotAllowed(context);
            return;
        }

        CancellationToken cancellationToken = context.RequestAborted;
        if (!await AuthorizeAnyImportMutationAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var parseResult = await ParseMultipartImportUploadAsync(
            context,
            importService,
            ResolveMaxImportBytes(context.RequestServices),
            securityOptions.Value.MaxSecurityScanSizeBytes,
            cancellationToken);

        if (parseResult.ErrorMessage != null)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                parseResult.ErrorMessage,
                parseResult.StatusCode ?? StatusCodes.Status400BadRequest);
            return;
        }

        try
        {
            await ExecuteIdempotentStagedImportAsync(context, parseResult.Request!, cancellationToken);
        }
        catch (OperationCanceledException) when (IsCancelledOrTimedOut(context))
        {
            throw;
        }
        catch (ImportJobQueueFullException)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Import job queue is full. Retry later.",
                StatusCodes.Status429TooManyRequests);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, parseResult.Request?.TableName ?? "unknown", ex);
            // Provide generic error message - details logged for debugging
            await AdminResponseWriter.WriteErrorAsync(context, "Import failed: invalid or unsupported file format", StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: top-level endpoint boundary after the specific
        // format/validation cases above; any remaining unexpected failure maps to a
        // generic 500 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, parseResult.Request?.TableName ?? "unknown", ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Import failed", StatusCodes.Status500InternalServerError);
        }
    }

    private static Task HandleGetMethodNotAllowed(HttpContext context)
    {
        var allowedMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HttpMethods.Get };
        return ValidationErrorHelpers.WriteAdminMethodNotAllowedAsync(context, allowedMethods, context.RequestAborted);
    }

    private static Task HandlePostMethodNotAllowed(HttpContext context)
    {
        var allowedMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HttpMethods.Post };
        return ValidationErrorHelpers.WriteAdminMethodNotAllowedAsync(context, allowedMethods, context.RequestAborted);
    }

    private static async Task HandlePreviewFileFromUrl(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePostMethodNotAllowed(context);
            return;
        }

        CancellationToken cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var body = await ImportRequestFields.ReadJsonAsync(context, ImportJsonContext.Default.PreviewUrlImportRequest, cancellationToken);
        if (body.Error is not null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, body.Error, body.StatusCode);
            return;
        }

        var request = body.Value!;
        if (string.IsNullOrWhiteSpace(request.SourceUrl))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "SourceUrl is required", StatusCodes.Status400BadRequest);
            return;
        }

        IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var staged = await DownloadRemoteImportSourceAsync(
            context,
            request.SourceUrl,
            request.FileName,
            importService,
            importService.Limits.MaxPreviewSizeBytes,
            securityOptions.Value.MaxSecurityScanSizeBytes,
            cancellationToken);

        if (staged.ErrorMessage != null)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                staged.ErrorMessage,
                staged.StatusCode ?? StatusCodes.Status400BadRequest);
            return;
        }

        try
        {
            await using var previewStream = OpenSequentialReadStream(
                staged.File!.LocalFilePath,
                importService.Limits.StreamBufferSize);
            FilePreview preview = await importService.PreviewFileAsync(
                previewStream,
                staged.File.FileName,
                cancellationToken);
            preview = await EnrichPreviewCoordinateSystemAsync(context, preview, cancellationToken);
            IResult result = Results.Json(preview, ImportJsonContext.Default.FilePreview);
            await result.ExecuteAsync(context);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException or JsonException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.PreviewFailed(logger, staged.File?.FileName ?? "unknown", ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to preview file", StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: top-level endpoint boundary after the specific
        // format/validation cases above; any remaining unexpected failure maps to a
        // generic 500 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.PreviewFailed(logger, staged.File?.FileName ?? "unknown", ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to preview file", StatusCodes.Status500InternalServerError);
        }
        finally
        {
            MultipartParsingHelpers.TryDeleteFile(staged.File?.LocalFilePath);
        }
    }

    private static async Task HandleImportFileFromUrl(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePostMethodNotAllowed(context);
            return;
        }

        CancellationToken cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        if (!await AuthorizeAnyImportMutationAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var body = await ImportRequestFields.ReadJsonAsync(context, ImportJsonContext.Default.ImportUrlImportRequest, cancellationToken);
        if (body.Error is not null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, body.Error, body.StatusCode);
            return;
        }

        var request = body.Value!;
        if (!await AuthorizeImportMutationAsync(context, request.LoadMode.ToLoadMode(), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.SourceUrl))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "SourceUrl is required", StatusCodes.Status400BadRequest);
            return;
        }

        if (string.IsNullOrWhiteSpace(request.TableName))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Table name is required", StatusCodes.Status400BadRequest);
            return;
        }

        if (ImportTableNameRule.FindViolation(request.TableName) is { } tableNameViolation)
        {
            await AdminResponseWriter.WriteErrorAsync(context, tableNameViolation, StatusCodes.Status400BadRequest);
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.TargetSchema) &&
            !ImportValidationHelpers.IsValidSchemaName(request.TargetSchema))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Invalid target schema. Use only letters, numbers, and underscores.",
                StatusCodes.Status400BadRequest);
            return;
        }

        if (!ImportValidationHelpers.IsPermittedTargetSchema(request.TargetSchema, context.RequestServices))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                ImportTargetSchemaPolicy.NotOperationalSchemaMessage,
                StatusCodes.Status400BadRequest);
            return;
        }

        // A forced background import on a host without a runner is refused before the download;
        // a size-triggered one is refused once the size is known.
        if (request.ForceBackground && !CanAcceptBackgroundImports(context.RequestServices))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                BackgroundImportUnavailableMessage,
                StatusCodes.Status503ServiceUnavailable);
            return;
        }

        IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var staged = await DownloadRemoteImportSourceAsync(
            context,
            request.SourceUrl,
            request.FileName,
            importService,
            ResolveMaxImportBytes(context.RequestServices),
            securityOptions.Value.MaxSecurityScanSizeBytes,
            cancellationToken);

        if (staged.ErrorMessage != null)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                staged.ErrorMessage,
                staged.StatusCode ?? StatusCodes.Status400BadRequest);
            return;
        }

        var executionRequest = new ImportExecutionRequest
        {
            File = staged.File!,
            TableName = request.TableName,
            SourceKind = "url",
            SourceUrl = request.SourceUrl,
            SourceSrid = request.SourceSrid,
            DatumTransformationWkid = request.DatumTransformationWkid,
            DatumTransformationName = request.DatumTransformationName,
            CoordinateEpoch = request.CoordinateEpoch,
            TargetSrid = request.TargetSrid,
            TargetSchema = request.TargetSchema,
            LoadMode = request.LoadMode.ToLoadMode(),
            KeyField = NormalizeKeyField(request.KeyField),
            ForceBackground = request.ForceBackground,
            TrackProgress = request.TrackProgress
        };

        try
        {
            await ExecuteStagedImportAsync(context, executionRequest, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ImportJobQueueFullException)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Import job queue is full. Retry later.",
                StatusCodes.Status429TooManyRequests);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, executionRequest.TableName, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Import failed: invalid or unsupported file format", StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: top-level endpoint boundary after the specific
        // format/validation cases above; any remaining unexpected failure maps to a
        // generic 500 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, executionRequest.TableName, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Import failed", StatusCodes.Status500InternalServerError);
        }
    }

    internal static Task<bool> AuthorizeImportMutationAsync(HttpContext context, CancellationToken cancellationToken)
        => AuthorizeImportMutationAsync(context, ImportLoadMode.CreateOnly, cancellationToken);

    internal static async Task<bool> AuthorizeImportMutationAsync(
        HttpContext context,
        ImportLoadMode loadMode,
        CancellationToken cancellationToken)
    {
        if (await ImportAdminAuthorization.IsAuthorizedAsync(
                new ImportAuthorizationRequest(context, context.User, loadMode),
                cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var denial = context.User.Identity?.IsAuthenticated == true
            ? Results.Forbid()
            : Results.Unauthorized();
        await denial.ExecuteAsync(context);
        return false;
    }

    internal static async Task<bool> AuthorizeAnyImportMutationAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (await ImportAdminAuthorization.IsAuthorizedForAnyLoadModeAsync(context, context.User, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var denial = context.User.Identity?.IsAuthenticated == true
            ? Results.Forbid()
            : Results.Unauthorized();
        await denial.ExecuteAsync(context);
        return false;
    }

    internal const string BackgroundImportUnavailableMessage =
        "Background import service not available. File is too large for synchronous import.";

    internal static bool CanAcceptBackgroundImports(IServiceProvider services)
        => services.GetService<IImportJobService>() is not null
            && services.GetService<IBackgroundImportRunnerInfo>() is not { AcceptsBackgroundImports: false };

    private static async Task ExecuteStagedImportAsync(
        HttpContext context,
        ImportExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var cloudStorage = context.RequestServices.GetService<ICloudFileStorage>();
        var inlineImportToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var deleteLocalFile = true;
        var deleteCloudFile = false;
        string? cloudFileId = null;
        string? uploadId = request.UploadId;

        try
        {
            if (!await AuthorizeImportMutationAsync(context, request.LoadMode, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            // Allocate the operation identity at the authenticated boundary, before any
            // progress write, provider upload or request-abort cleanup can use it.
            request = request with { UploadId = Guid.NewGuid().ToString() };
            uploadId = request.UploadId;
            IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
            var limits = importService.Limits;
            // A slow transfer can spend the request budget before the import starts; such a file
            // is queued too, so a retry over the same link does not time out the same way.
            var shouldQueueBackground = request.ForceBackground
                || request.File.SizeBytes > limits.BackgroundJobThresholdBytes
                || inlineImportToken.IsCancellationRequested;

            // Decide before staging anything whether this host can run a background
            // import at all. A Lambda host without a durable runner (and any host without a job
            // service) refuses with the typed 503 instead of accepting work it cannot finish.
            if (shouldQueueBackground && !CanAcceptBackgroundImports(context.RequestServices))
            {
                await AdminResponseWriter.WriteErrorAsync(
                    context,
                    BackgroundImportUnavailableMessage,
                    StatusCodes.Status503ServiceUnavailable);
                return;
            }

            if (cloudStorage != null && (shouldQueueBackground || request.File.SizeBytes > 10 * 1024 * 1024))
            {
                var cloudUploadResult = await UploadStagedFileToCloudAsync(context, request, cloudStorage, cancellationToken);
                if (!cloudUploadResult.Success)
                {
                    await AdminResponseWriter.WriteErrorAsync(
                        context,
                        cloudUploadResult.ErrorMessage ?? "Failed to upload file to cloud storage.",
                        StatusCodes.Status500InternalServerError);
                    return;
                }

                cloudFileId = cloudUploadResult.CloudFileId;
                uploadId = cloudUploadResult.UploadId;
                deleteCloudFile = !string.IsNullOrWhiteSpace(cloudFileId);
            }
            else if (!string.IsNullOrWhiteSpace(uploadId))
            {
                // Server-side multipart parsing can only expose progress after the
                // upload has been accepted because form fields may arrive after the
                // file section. The import job progress is authoritative from here.
                await ReportAcceptedUploadAsync(context, uploadId, request, cancellationToken).ConfigureAwait(false);
            }

            var importRequest = ImportRequester.Attach(context, new ImportRequest
            {
                OperationInstanceId = ReadLineageHeader(context, "X-Honua-Operation-Instance-Id"),
                TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
                CorrelationId = context.TraceIdentifier,
                AuditId = ReadLineageHeader(context, "X-Honua-Audit-Id"),
                ProposalId = ReadLineageHeader(context, "X-Honua-Proposal-Id"),
                CloudFileId = cloudFileId,
                LocalFilePath = cloudFileId == null ? request.File.LocalFilePath : null,
                FileName = request.File.FileName,
                SourceKind = cloudFileId != null ? "cloud-file" : request.SourceKind,
                SourceUrl = request.SourceUrl,
                UploadId = uploadId,
                TableName = request.TableName,
                TargetSchema = request.TargetSchema,
                SourceSrid = request.SourceSrid,
                SourceLayer = request.SourceLayer,
                CsvOptions = CsvOptionsFor(request),
                DatumTransformationWkid = request.DatumTransformationWkid,
                DatumTransformationName = request.DatumTransformationName,
                CoordinateEpoch = request.CoordinateEpoch,
                TargetSrid = request.TargetSrid,
                LoadMode = request.LoadMode,
                KeyColumns = SplitKeyColumns(request.KeyField),
                ReportId = uploadId,
                AppendOnceId = shouldQueueBackground ? null : request.AppendOnceId,
            });

            if (shouldQueueBackground)
            {
                var jobService = context.RequestServices.GetService<IImportJobService>();
                if (jobService == null)
                {
                    await AdminResponseWriter.WriteErrorAsync(
                        context,
                        BackgroundImportUnavailableMessage,
                        StatusCodes.Status503ServiceUnavailable);
                    return;
                }

                // ADR-0060: a background import is consumed by a worker in a later
                // request, possibly on a different node. Its staged input must live in the
                // shared object store (ICloudFileStorage), never on this node's local temp
                // disk. cloudFileId is null only when no file storage is configured; refuse
                // to queue in that case rather than stranding cross-request state on local
                // disk that another node cannot read.
                if (cloudFileId == null)
                {
                    await AdminResponseWriter.WriteErrorAsync(
                        context,
                        "Background import requires shared file storage. Configure FileStorage or retry as a synchronous import.",
                        StatusCodes.Status503ServiceUnavailable);
                    return;
                }

                var jobId = await jobService.QueueImportAsync(importRequest, request.File.SizeBytes, cancellationToken);
                ImportIdempotency.FinishDespiteDisconnect(context);
                // Ownership of the cloud-staged blob transferred to the background worker.
                deleteCloudFile = false;

                // The local staging file is within-request scratch; the durable copy the worker
                // reads lives in object storage (CloudFileId). Always delete the local temp.
                deleteLocalFile = true;

                var response = new BackgroundImportResponse
                {
                    JobId = jobId,
                    Message = "File queued for background processing",
                    StatusUrl = $"/api/v1/admin/import/jobs/{jobId}",
                    CancelUrl = $"/api/v1/admin/import/jobs/{jobId}/cancel",
                    UploadId = uploadId,
                    OperationInstanceId = importRequest.OperationInstanceId,
                    CorrelationId = importRequest.CorrelationId,
                    AuditId = importRequest.AuditId,
                    ProposalId = importRequest.ProposalId
                };

                IResult result = Results.Json(
                    response,
                    ImportJsonContext.Default.BackgroundImportResponse,
                    statusCode: StatusCodes.Status202Accepted);
                await result.ExecuteAsync(context);
                return;
            }

            ImportResult importResult = await importService.ImportFileAsync(importRequest, inlineImportToken);
            importResult = importResult with
            {
                SourceKind = importRequest.SourceKind,
                SourceUrl = importRequest.SourceUrl,
                UploadId = importRequest.UploadId,
                CloudFileId = importRequest.CloudFileId
            };

            // Re-importing into a table that is already published leaves the canonical
            // `honua.features` snapshot — and the MVT/tiles built from it — stale, while the
            // feature-query paths read the live source. Rebuild the snapshot so tiles stay
            // consistent with the freshly imported data.
            if (importResult.Success)
            {
                ImportIdempotency.FinishDespiteDisconnect(context);
                var snapshotSchema = string.IsNullOrWhiteSpace(importResult.Schema)
                    ? importRequest.TargetSchema
                    : importResult.Schema;
                var snapshotTable = string.IsNullOrWhiteSpace(importResult.PhysicalTableName)
                    ? ImportedTableNames.Current(importRequest.TableName)
                    : importResult.PhysicalTableName;
                if (!await RefreshPublishedSnapshotAsync(context, snapshotSchema, snapshotTable, CancellationToken.None))
                {
                    importResult = ImportFailureCodes.WithPublishedLayerNotRefreshed(importResult);
                    var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
                    await ImportedSnapshotRefresher.RecordPublishedLayerNotRefreshedAsync(
                        new(context.RequestServices, exception => Log.SnapshotRefreshFailed(logger, snapshotTable, exception)),
                        importResult,
                        CancellationToken.None);
                }
            }

            IResult syncResult = importResult.Success
                ? Results.Json(importResult, ImportJsonContext.Default.ImportResult)
                : ImportFailureProblem.Create(context, importResult);
            await syncResult.ExecuteAsync(context);
        }
        catch (OperationCanceledException) when (inlineImportToken.IsCancellationRequested)
        {
            if (cloudStorage != null && !string.IsNullOrEmpty(uploadId))
            {
                try
                {
                    _ = await cloudStorage.CancelUploadAsync(uploadId, CancellationToken.None);
                }
                // Intentionally generic: best-effort cleanup of a cancelled upload; a cleanup
                // failure must not mask the cancellation being rethrown below.
                catch (Exception cleanupEx) when (cleanupEx is not OutOfMemoryException)
                {
                    var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
                    Log.CleanupFailed(logger, uploadId, cleanupEx);
                }
            }

            throw;
        }
        finally
        {
            if (deleteCloudFile && cloudStorage != null && !string.IsNullOrWhiteSpace(cloudFileId))
            {
                await TryDeleteCloudStagedFileAsync(context, cloudStorage, cloudFileId).ConfigureAwait(false);
            }

            if (deleteLocalFile)
            {
                MultipartParsingHelpers.TryDeleteFile(request.File.LocalFilePath);
            }
        }
    }

    private static async Task TryDeleteCloudStagedFileAsync(
        HttpContext context,
        ICloudFileStorage cloudStorage,
        string cloudFileId)
    {
        try
        {
            _ = await cloudStorage.DeleteAsync(cloudFileId, CancellationToken.None);
        }
        // Intentionally generic: best-effort cleanup of an orphaned or completed cloud-staged file;
        // cleanup failures must not mask the request outcome or original exception.
        catch (Exception cleanupEx) when (cleanupEx is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.CleanupFailed(logger, cloudFileId, cleanupEx);
        }
    }

    // False when a layer published from the table could not be refreshed and still serves the previous rows.
    private static Task<bool> RefreshPublishedSnapshotAsync(
        HttpContext context,
        string? targetSchema,
        string tableName,
        CancellationToken cancellationToken)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
        return ImportedSnapshotRefresher.RefreshAsync(
            new(context.RequestServices, exception => Log.SnapshotRefreshFailed(logger, tableName, exception)),
            new ImportedSnapshotRefresher.ImportedTable(targetSchema, tableName),
            cancellationToken);
    }

    private static async Task<CloudUploadStageResult> UploadStagedFileToCloudAsync(
        HttpContext context,
        ImportExecutionRequest request,
        ICloudFileStorage cloudStorage,
        CancellationToken cancellationToken)
    {
        var uploadId = string.IsNullOrWhiteSpace(request.UploadId) ? Guid.NewGuid().ToString() : request.UploadId!;
        var progressReporter = request.TrackProgress || !string.IsNullOrWhiteSpace(request.UploadId)
            ? CreateUploadProgressReporter(context, uploadId)
            : null;
        var contentType = string.IsNullOrWhiteSpace(request.File.ContentType)
            ? "application/octet-stream"
            : request.File.ContentType!;

        await using var uploadStream = OpenSequentialReadStream(
            request.File.LocalFilePath,
            context.RequestServices.GetRequiredService<IFileImportService>().Limits.StreamBufferSize);

        var uploadRequest = new FileUploadRequest
        {
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
            Content = uploadStream,
            FileName = request.File.FileName,
            ContentType = contentType,
            SizeBytes = request.File.SizeBytes,
            TimeToLive = TimeSpan.FromDays(1),
            Folder = "imports",
            Progress = progressReporter,
            UploadId = uploadId,
            Metadata = new Dictionary<string, string>
            {
                ["tableName"] = request.TableName,
                ["uploadedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["sourceKind"] = request.SourceKind,
                ["sourceUrl"] = request.SourceUrl ?? string.Empty,
                ["sourceSrid"] = request.SourceSrid?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["targetSrid"] = request.TargetSrid?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
            }.ToImmutableDictionary()
        };

        var uploadResult = await cloudStorage.UploadAsync(uploadRequest, cancellationToken);
        if (!uploadResult.Success || uploadResult.File == null)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.CloudUploadFailed(
                logger,
                request.File.FileName,
                uploadResult.ErrorMessage ?? "Unknown cloud upload failure");
            return new CloudUploadStageResult
            {
                Success = false,
                ErrorMessage = "Failed to upload file to cloud storage."
            };
        }

        return new CloudUploadStageResult
        {
            Success = true,
            CloudFileId = uploadResult.File.FileId,
            UploadId = uploadId
        };
    }

    private static async Task ReportAcceptedUploadAsync(
        HttpContext context,
        string uploadId,
        ImportExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var progressStore = context.RequestServices.GetService<IUploadProgressStore>();
        if (progressStore == null)
        {
            return;
        }

        var acceptedAt = DateTimeOffset.UtcNow;
        var progress = new UploadProgress
        {
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
            UploadId = uploadId,
            Status = OperationStatus.Completed,
            BytesUploaded = request.File.SizeBytes,
            TotalBytes = request.File.SizeBytes,
            FileName = request.File.FileName,
            ContentType = request.File.ContentType,
            StartedAt = acceptedAt,
            CompletedAt = acceptedAt,
            CurrentPhase = "Upload accepted; import job progress is available"
        };

        await progressStore.SetProgressAsync(uploadId, progress, TimeSpan.FromHours(1), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<MultipartImportParseResult> ParseMultipartImportUploadAsync(
        HttpContext context,
        IFileImportService importService,
        long maxFileSizeBytes,
        long maxScanSizeBytes,
        CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType))
        {
            return MultipartImportParseResult.Failure("Invalid multipart content type.", StatusCodes.Status400BadRequest);
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (!MultipartBodyFailure.IsUsableBoundary(boundary))
        {
            return MultipartImportParseResult.Failure(MultipartBodyFailure.InvalidBoundaryMessage, StatusCodes.Status400BadRequest);
        }

        var reader = new MultipartReader(boundary, context.Request.Body);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        StagedImportFile? stagedFile = null;
        var sectionCount = 0;
        var totalFormFieldBytes = 0;

        try
        {
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(cancellationToken)) != null)
            {
                if (++sectionCount > MultipartParsingHelpers.MaxMultipartSections)
                {
                    MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
                    return MultipartImportParseResult.Failure(
                        MultipartParsingHelpers.TooManySectionsMessage,
                        StatusCodes.Status400BadRequest);
                }

                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var contentDisposition))
                {
                    continue;
                }

                if (MultipartParsingHelpers.HasFileContentDisposition(contentDisposition))
                {
                    if (stagedFile != null)
                    {
                        MultipartParsingHelpers.TryDeleteFile(stagedFile.LocalFilePath);
                        return MultipartImportParseResult.Failure("Only one file upload is supported per request.", StatusCodes.Status400BadRequest);
                    }

                    var fileName = MultipartParsingHelpers.ResolveFileName(contentDisposition);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        return MultipartImportParseResult.Failure("File name is required", StatusCodes.Status400BadRequest);
                    }

                    stagedFile = await StageImportSourceAsync(
                        section.Body,
                        fileName,
                        section.ContentType,
                        importService,
                        maxFileSizeBytes,
                        maxScanSizeBytes,
                        cancellationToken);
                    continue;
                }

                if (MultipartParsingHelpers.HasFormDataContentDisposition(contentDisposition))
                {
                    var fieldName = HeaderUtilities.RemoveQuotes(contentDisposition.Name).Value;
                    if (!string.IsNullOrWhiteSpace(fieldName))
                    {
                        if (fields.ContainsKey(fieldName))
                        {
                            MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
                            return MultipartImportParseResult.Failure(ImportRequestFields.RepeatedFieldMessage(fieldName), StatusCodes.Status400BadRequest);
                        }

                        if (!IsKnownMultipartImportField(fieldName))
                        {
                            MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
                            return MultipartImportParseResult.Failure(ImportRequestFields.UnknownFieldMessage(fieldName), StatusCodes.Status400BadRequest);
                        }

                        var remainingFormBytes = MultipartParsingHelpers.MaxTotalFormFieldBytes - totalFormFieldBytes;
                        if (remainingFormBytes <= 0)
                        {
                            MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
                            return MultipartImportParseResult.Failure(MultipartParsingHelpers.FormFieldsTooLargeMessage, StatusCodes.Status400BadRequest);
                        }

                        var (fieldValue, fieldBytes) = await MultipartParsingHelpers.ReadBoundedFormFieldAsync(
                            section,
                            remainingFormBytes,
                            cancellationToken);
                        totalFormFieldBytes += fieldBytes;
                        fields.Add(fieldName, fieldValue);
                    }
                }
            }

            if (stagedFile == null)
            {
                return MultipartImportParseResult.Failure("File is required", StatusCodes.Status400BadRequest);
            }

            if (ImportRequestFields.FindMultipartProblem(fields) is { } fieldProblem)
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFile.LocalFilePath);
                return MultipartImportParseResult.Failure(fieldProblem, StatusCodes.Status400BadRequest);
            }

            if (!fields.TryGetValue("TableName", out var tableName) || string.IsNullOrWhiteSpace(tableName))
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFile.LocalFilePath);
                return MultipartImportParseResult.Failure("Table name is required", StatusCodes.Status400BadRequest);
            }

            if (ImportTableNameRule.FindViolation(tableName) is { } tableNameViolation)
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFile.LocalFilePath);
                return MultipartImportParseResult.Failure(tableNameViolation, StatusCodes.Status400BadRequest);
            }

            var targetSchema = NormalizeOptionalField(fields, "TargetSchema");
            if (!string.IsNullOrWhiteSpace(targetSchema) &&
                !ImportValidationHelpers.IsValidSchemaName(targetSchema))
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFile.LocalFilePath);
                return MultipartImportParseResult.Failure(
                    "Invalid target schema. Use only letters, numbers, and underscores.",
                    StatusCodes.Status400BadRequest);
            }

            if (!ImportValidationHelpers.IsPermittedTargetSchema(targetSchema, context.RequestServices))
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFile.LocalFilePath);
                return MultipartImportParseResult.Failure(
                    ImportTargetSchemaPolicy.NotOperationalSchemaMessage,
                    StatusCodes.Status400BadRequest);
            }

            var request = new ImportExecutionRequest
            {
                File = stagedFile,
                TableName = tableName,
                UploadId = NormalizeOptionalOperationId(fields, "UploadId"),
                SourceSrid = ParseOptionalSrid(fields, "SourceSrid"),
                SourceLayer = fields.GetValueOrDefault("SourceLayer") is { Length: > 0 } layer ? layer.Trim() : null,
                CsvEncoding = NormalizeOptionalField(fields, "Encoding"),
                LongitudeColumn = NormalizeOptionalField(fields, "LongitudeColumn"),
                LatitudeColumn = NormalizeOptionalField(fields, "LatitudeColumn"),
                TargetSrid = ParseOptionalSrid(fields, "TargetSrid"),
                DatumTransformationWkid = ParseDatumTransformationWkid(fields),
                DatumTransformationName = fields.GetValueOrDefault("DatumTransformationName"),
                CoordinateEpoch = ParseCoordinateEpoch(fields),
                TargetSchema = targetSchema,
                LoadMode = (ImportUploadLoadModes.Find(fields.GetValueOrDefault(ImportUploadLoadModes.FieldName) ?? string.Empty) ?? ImportUploadLoadMode.CreateOnly).ToLoadMode(),
                KeyField = NormalizeOptionalField(fields, "KeyField"),
                ForceBackground = TryParseBool(fields, "ForceBackground"),
                TrackProgress = TryParseBool(fields, "TrackProgress")
            };

            return MultipartImportParseResult.Success(request);
        }
        catch (Exception ex) when (ex is ImportSourceRejectedException || (ex is IOException && MultipartBodyFailure.IsMalformedBody(ex)))
        {
            MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
            return RejectedUpload(ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
        {
            MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
            return MultipartImportParseResult.Failure(InvalidMultipartImportRequestMessage, StatusCodes.Status400BadRequest);
        }
        catch
        {
            MultipartParsingHelpers.TryDeleteFile(stagedFile?.LocalFilePath);
            throw;
        }
    }

    private static bool IsKnownMultipartImportField(string fieldName)
    {
        var probe = new Dictionary<string, string>(1, StringComparer.OrdinalIgnoreCase) { [fieldName] = string.Empty };
        return !string.Equals(
            ImportRequestFields.FindMultipartProblem(probe),
            ImportRequestFields.UnknownFieldMessage(fieldName),
            StringComparison.Ordinal);
    }

    private static async Task<RemoteImportDownloadResult> DownloadRemoteImportSourceAsync(
        HttpContext context,
        string sourceUrl,
        string? fileNameOverride,
        IFileImportService importService,
        long maxFileSizeBytes,
        long maxScanSizeBytes,
        CancellationToken cancellationToken)
    {
        var validation = await ImportSourceUrlValidation.ValidateAsync(sourceUrl, cancellationToken);
        if (!validation.IsValid)
        {
            return RemoteImportDownloadResult.Failure(
                validation.ErrorMessage ?? "SourceUrl is invalid.",
                StatusCodes.Status400BadRequest);
        }

        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var sourceUri))
        {
            return RemoteImportDownloadResult.Failure("SourceUrl is invalid.", StatusCodes.Status400BadRequest);
        }

        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, sourceUri);
        var sent = await RemoteImportSourceFailure.SendAsync(context, requestMessage, cancellationToken);
        if (sent.Failure is not null)
        {
            return sent.Failure;
        }

        using var response = sent.Response!;

        // If the server responds with a redirect, reject it rather than following
        // to an unvalidated destination (SSRF defense).
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            return RemoteImportDownloadResult.Failure(
                "Source URL returned a redirect, which is not permitted.",
                StatusCodes.Status400BadRequest);
        }

        if (!response.IsSuccessStatusCode)
        {
            return RemoteImportDownloadResult.Failure(
                $"Failed to fetch source object: {(int)response.StatusCode} {response.ReasonPhrase}",
                StatusCodes.Status502BadGateway);
        }

        var fileName = ResolveRemoteFileName(
            sourceUri,
            response.Content.Headers.ContentDisposition?.FileNameStar,
            response.Content.Headers.ContentDisposition?.FileName,
            fileNameOverride);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return RemoteImportDownloadResult.Failure(
                "Unable to determine file name for remote import source.",
                StatusCodes.Status400BadRequest);
        }

        try
        {
            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var stagedFile = await StageImportSourceAsync(
                responseStream,
                fileName,
                response.Content.Headers.ContentType?.MediaType,
                importService,
                maxFileSizeBytes,
                maxScanSizeBytes,
                cancellationToken);
            return RemoteImportDownloadResult.Success(stagedFile);
        }
        catch (ImportSourceRejectedException ex)
        {
            return RemoteImportDownloadResult.Failure(ex.Message, ex.StatusCode);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
        {
            return RemoteImportDownloadResult.Failure(
                "Invalid remote import source.",
                StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (RemoteImportSourceFailure.Classify(ex, context.RequestAborted) is { } sourceFailure)
        {
            return sourceFailure;
        }
    }

    private static async Task<StagedImportFile> StageImportSourceAsync(
        Stream sourceStream,
        string originalFileName,
        string? contentType,
        IFileImportService importService,
        long maxFileSizeBytes,
        long maxScanSizeBytes,
        CancellationToken cancellationToken)
    {
        var safeFileName = FileUploadSecurity.SanitizeFileName(originalFileName);
        var extension = Path.GetExtension(safeFileName);
        if (string.Equals(extension, ".shp", StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportSourceRejectedException(BareShapefileMessage);
        }

        var tempFilePath = CreateStagedImportFilePath(safeFileName);
        try
        {
            long sizeBytes;
            try
            {
                sizeBytes = await MultipartParsingHelpers.CopyStreamToTempFileAsync(sourceStream, tempFilePath, maxFileSizeBytes, cancellationToken);
            }
            catch (InvalidDataException sizeExceeded)
            {
                throw ImportSourceRejectedException.TooLarge(sizeExceeded.Message);
            }

            var validation = await FileUploadSecurity.ValidateFileAsync(
                safeFileName,
                string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
                sizeBytes,
                () => OpenSequentialReadStream(tempFilePath, importService.Limits.StreamBufferSize),
                maxFileSizeBytes,
                maxScanSizeBytes,
                cancellationToken);
            if (!validation.IsValid)
            {
                throw new ImportSourceRejectedException(validation.ErrorMessage ?? "File validation failed.");
            }

            EnsureReadableFormat(importService, safeFileName, sizeBytes);

            return new StagedImportFile
            {
                FileName = safeFileName,
                ContentType = contentType,
                LocalFilePath = tempFilePath,
                SizeBytes = sizeBytes
            };
        }
        catch
        {
            MultipartParsingHelpers.TryDeleteFile(tempFilePath);
            throw;
        }
    }

    private static string? ResolveRemoteFileName(
        Uri sourceUri,
        string? contentDispositionFileNameStar,
        string? contentDispositionFileName,
        string? fileNameOverride)
    {
        if (!string.IsNullOrWhiteSpace(fileNameOverride))
        {
            return fileNameOverride;
        }

        if (!string.IsNullOrWhiteSpace(contentDispositionFileNameStar))
        {
            return HeaderUtilities.RemoveQuotes(contentDispositionFileNameStar).Value;
        }

        if (!string.IsNullOrWhiteSpace(contentDispositionFileName))
        {
            return HeaderUtilities.RemoveQuotes(contentDispositionFileName).Value;
        }

        var fileName = Path.GetFileName(sourceUri.AbsolutePath);
        return string.IsNullOrWhiteSpace(fileName) ? null : WebUtility.UrlDecode(fileName);
    }

    private static int? ParseOptionalSrid(Dictionary<string, string> fields, string fieldName)
    {
        if (!fields.TryGetValue(fieldName, out var value) || string.IsNullOrWhiteSpace(value)) return null;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        throw new ImportSourceRejectedException("The coordinate-system code must be an integer.");
    }

    private static int? ParseDatumTransformationWkid(Dictionary<string, string> fields)
    {
        if (!fields.TryGetValue("DatumTransformationWkid", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wkid) || wkid <= 0)
        {
            throw new ImportSourceRejectedException("DatumTransformationWkid must be a positive integer.");
        }

        return wkid;
    }

    private static double? ParseCoordinateEpoch(Dictionary<string, string> fields)
    {
        if (!fields.TryGetValue("CoordinateEpoch", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch) || !double.IsFinite(epoch))
        {
            throw new ImportSourceRejectedException("coordinateEpoch must be a finite decimal year.");
        }

        return epoch;
    }

    private static string? NormalizeOptionalOperationId(Dictionary<string, string> fields, string fieldName)
    {
        if (!fields.TryGetValue(fieldName, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 128 || trimmed.Any(static ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':')))
        {
            throw new ImportSourceRejectedException("UploadId contains invalid characters.");
        }

        return trimmed;
    }

    internal static string? NormalizeKeyField(string? keyField)
        => string.IsNullOrWhiteSpace(keyField) ? null : keyField.Trim();

    internal static IReadOnlyList<string> SplitKeyColumns(string? keyField)
        => string.IsNullOrWhiteSpace(keyField)
            ? []
            : keyField.Split(',', StringSplitOptions.TrimEntries);

    private static CsvImportOptions? CsvOptionsFor(ImportExecutionRequest request)
        => request is { CsvEncoding: null, LongitudeColumn: null, LatitudeColumn: null }
            ? null
            : new CsvImportOptions { Encoding = request.CsvEncoding, LongitudeColumn = request.LongitudeColumn, LatitudeColumn = request.LatitudeColumn };

    private static CsvImportOptions? PreviewCsvOptions(IFormCollection form)
        => (PreviewField(form, "LongitudeColumn"), PreviewField(form, "LatitudeColumn"), PreviewField(form, "Encoding")) is var (longitude, latitude, encoding)
            && (longitude ?? latitude ?? encoding) is not null
                ? new CsvImportOptions { LongitudeColumn = longitude, LatitudeColumn = latitude, Encoding = encoding }
                : null;

    private static string? NormalizeOptionalField(Dictionary<string, string> fields, string fieldName)
        => fields.TryGetValue(fieldName, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static bool TryParseBool(Dictionary<string, string> fields, string fieldName)
        => fields.TryGetValue(fieldName, out var value) &&
           bool.TryParse(value, out var parsed) &&
           parsed;

    // ADR-0060: the staging directory is strictly WITHIN-REQUEST scratch. A staged
    // file is consumed and deleted inside the same HTTP request: the synchronous import path
    // reads it directly and the finally block deletes it, while the background path first
    // copies it into the shared object store (ICloudFileStorage) and hands the worker a
    // CloudFileId, then deletes the local temp. No durable, cross-request, or cross-node state
    // may be left under this path — a background job must never be queued referencing it.
    private static string CreateStagedImportFilePath(string fileName)
    {
        // Directly under the temp path: no shared fixed directory another local user could
        // pre-create; the copy creates the file exclusively and owner-only.
        return PrivateTempFile.NewPath("honua-import-staging-", Path.GetExtension(fileName));
    }

    private static FileStream OpenSequentialReadStream(string path, int bufferSize)
        => new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = bufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });


    private static async Task HandleGetLimits(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await HandleGetMethodNotAllowed(context);
            return;
        }

        IFileImportService importService = context.RequestServices.GetRequiredService<IFileImportService>();
        var limits = importService.Limits;

        IResult result = Results.Json(limits, ImportJsonContext.Default.ImportLimits);
        await result.ExecuteAsync(context);
    }

    private static async Task HandleGetUploadProgress(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await HandleGetMethodNotAllowed(context);
            return;
        }

        var uploadId = context.GetRouteValue("uploadId")?.ToString();
        if (string.IsNullOrEmpty(uploadId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Upload ID is required", StatusCodes.Status400BadRequest);
            return;
        }

        CancellationToken cancellationToken = context.RequestAborted;
        var progressStore = context.RequestServices.GetService<IUploadProgressStore>();
        if (progressStore != null)
        {
            var storedProgress = await progressStore.GetProgressAsync(uploadId, cancellationToken);
            if (storedProgress != null)
            {
                if (!await OperationTenantAuthorization.CanAccessOperationAsync(context, storedProgress, cancellationToken))
                {
                    await AdminResponseWriter.WriteErrorAsync(context, "Upload not found", StatusCodes.Status404NotFound);
                    return;
                }

                IResult storedResult = Results.Json(storedProgress, ImportJsonContext.Default.UploadProgress);
                await storedResult.ExecuteAsync(context);
                return;
            }
        }

        var cloudStorage = context.RequestServices.GetService<ICloudFileStorage>();
        if (cloudStorage == null)
        {
            await WriteMissingCloudStorageProgressErrorAsync(context, progressStore);
            return;
        }

        var progress = await cloudStorage.GetUploadProgressAsync(uploadId, cancellationToken);

        if (progress == null || !await OperationTenantAuthorization.CanAccessOperationAsync(context, progress, cancellationToken))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Upload not found", StatusCodes.Status404NotFound);
            return;
        }

        IResult result = Results.Json(progress, ImportJsonContext.Default.UploadProgress);
        await result.ExecuteAsync(context);
    }

    private static async Task HandleCancelUpload(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePostMethodNotAllowed(context);
            return;
        }

        if (!await AuthorizeImportMutationAsync(context, context.RequestAborted).ConfigureAwait(false))
        {
            return;
        }

        var uploadId = context.GetRouteValue("uploadId")?.ToString();
        if (string.IsNullOrEmpty(uploadId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Upload ID is required", StatusCodes.Status400BadRequest);
            return;
        }

        var cloudStorage = context.RequestServices.GetService<ICloudFileStorage>();
        if (cloudStorage == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "File storage service not available", StatusCodes.Status503ServiceUnavailable);
            return;
        }

        CancellationToken cancellationToken = context.RequestAborted;
        var progressStore = context.RequestServices.GetService<IUploadProgressStore>();
        var progress = progressStore is null ? null : await progressStore.GetProgressAsync(uploadId, cancellationToken);
        progress ??= await cloudStorage.GetUploadProgressAsync(uploadId, cancellationToken);
        var cancelled = progress is not null
            && await OperationTenantAuthorization.CanAccessOperationAsync(context, progress, cancellationToken)
            && await cloudStorage.CancelUploadAsync(uploadId, cancellationToken);

        if (!cancelled)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Upload not found or already completed", StatusCodes.Status404NotFound);
            return;
        }

        var response = new CancelUploadResponse { UploadId = uploadId, Message = "Upload cancelled" };
        IResult result = Results.Json(response, ImportJsonContext.Default.CancelUploadResponse);
        await result.ExecuteAsync(context);
    }

    private static async Task HandleGetActiveUploads(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await HandleGetMethodNotAllowed(context);
            return;
        }

        CancellationToken cancellationToken = context.RequestAborted;
        var progressStore = context.RequestServices.GetService<IUploadProgressStore>();
        var cloudStorage = context.RequestServices.GetService<ICloudFileStorage>();
        if (cloudStorage == null && progressStore != null)
        {
            var uploadsFromStore = await progressStore.GetActiveUploadsAsync(cancellationToken);
            var storeResponse = new ActiveUploadsResponse { Uploads = await VisibleUploadsAsync(context, uploadsFromStore, cancellationToken) };
            IResult storeResult = Results.Json(storeResponse, ImportJsonContext.Default.ActiveUploadsResponse);
            await storeResult.ExecuteAsync(context);
            return;
        }

        if (cloudStorage == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "File storage service not available", StatusCodes.Status503ServiceUnavailable);
            return;
        }

        var uploads = await cloudStorage.GetActiveUploadsAsync(cancellationToken);

        var response = new ActiveUploadsResponse { Uploads = await VisibleUploadsAsync(context, uploads, cancellationToken) };
        IResult result = Results.Json(response, ImportJsonContext.Default.ActiveUploadsResponse);
        await result.ExecuteAsync(context);
    }

    private static async Task HandleGetActiveJobs(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await HandleGetMethodNotAllowed(context);
            return;
        }

        var jobService = context.RequestServices.GetService<IImportJobService>();
        if (jobService == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Import job service not available", StatusCodes.Status503ServiceUnavailable);
            return;
        }

        try
        {
            CancellationToken cancellationToken = context.RequestAborted;
            var jobs = await VisibleImportJobsAsync(context, await jobService.GetActiveJobsAsync(cancellationToken), cancellationToken);

            var response = new ActiveImportJobsResponse { Jobs = jobs.ToArray() };
            IResult result = Results.Json(response, ImportJsonContext.Default.ActiveImportJobsResponse);
            await result.ExecuteAsync(context);
        }
        // Intentionally generic: top-level endpoint boundary; any unexpected failure from the
        // job service maps to a generic 503 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, "jobs", ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Import job service unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<List<ImportProgress>> VisibleImportJobsAsync(
        HttpContext context,
        IReadOnlyList<ImportProgress> jobs,
        CancellationToken cancellationToken)
    {
        var visible = new List<ImportProgress>(jobs.Count);
        foreach (var job in jobs)
        {
            if (await OperationTenantAuthorization.CanAccessOperationAsync(context, job, cancellationToken).ConfigureAwait(false))
            {
                visible.Add(ForCaller(context, job));
            }
        }

        return visible;
    }

    private static ImportProgress ForCaller(HttpContext context, ImportProgress progress)
        => AdminDataReadAuthority.CoversEveryLayer(context) ? progress : progress.WithoutSourceValues();

    private static async Task<bool> CanAccessImportJobAsync(HttpContext context, IImportJobService jobService, string jobId)
    {
        var progress = await jobService.GetProgressAsync(jobId, context.RequestAborted).ConfigureAwait(false);
        return progress is not null
            && await OperationTenantAuthorization.CanAccessOperationAsync(context, progress, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task HandleGetImportJobStatus(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await HandleGetMethodNotAllowed(context);
            return;
        }

        var jobId = context.GetRouteValue("jobId")?.ToString();
        if (string.IsNullOrWhiteSpace(jobId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Job ID is required", StatusCodes.Status400BadRequest);
            return;
        }

        var jobService = context.RequestServices.GetService<IImportJobService>();
        if (jobService == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Import job service not available", StatusCodes.Status503ServiceUnavailable);
            return;
        }

        try
        {
            CancellationToken cancellationToken = context.RequestAborted;
            var progress = await jobService.GetProgressAsync(jobId, cancellationToken);

            if (progress == null || !await OperationTenantAuthorization.CanAccessOperationAsync(context, progress, cancellationToken))
            {
                await AdminResponseWriter.WriteErrorAsync(context, "Import job not found", StatusCodes.Status404NotFound);
                return;
            }

            progress = await EnrichImportReceiptAsync(context.RequestServices, progress, cancellationToken);
            progress = await ImportReportEndpoints.LinkReportAsync(context, progress);
            IResult result = Results.Json(ForCaller(context, progress), ImportJsonContext.Default.ImportProgress);
            await result.ExecuteAsync(context);
        }
        // Intentionally generic: top-level endpoint boundary; any unexpected failure from the
        // job service maps to a generic 503 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, jobId, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Import job service unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task HandleCancelImportJob(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePostMethodNotAllowed(context);
            return;
        }

        if (!await AuthorizeImportMutationAsync(context, context.RequestAborted).ConfigureAwait(false))
        {
            return;
        }

        var jobId = context.GetRouteValue("jobId")?.ToString();
        if (string.IsNullOrWhiteSpace(jobId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Job ID is required", StatusCodes.Status400BadRequest);
            return;
        }

        var jobService = context.RequestServices.GetService<IImportJobService>();
        if (jobService == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Import job service not available", StatusCodes.Status503ServiceUnavailable);
            return;
        }

        try
        {
            CancellationToken cancellationToken = context.RequestAborted;
            if (!await CanAccessImportJobAsync(context, jobService, jobId))
            {
                await AdminResponseWriter.WriteErrorAsync(context, "Import job not found", StatusCodes.Status404NotFound);
                return;
            }

            if (!await jobService.CancelJobAsync(jobId, cancellationToken))
            {
                await WriteCancelRefusedAsync(context, jobService, jobId);
                return;
            }

            var response = new CancelImportJobResponse
            {
                JobId = jobId,
                Message = "Import job cancellation requested"
            };

            IResult result = Results.Json(response, ImportJsonContext.Default.CancelImportJobResponse);
            await result.ExecuteAsync(context);
        }
        // Intentionally generic: top-level endpoint boundary; any unexpected failure from the
        // job service maps to a generic 503 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, jobId, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Import job service unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IFormFile? GetFormFile(IFormCollection form, string primaryName, string fallbackName) => form.Files.GetFile(primaryName) ?? form.Files.GetFile(fallbackName);

    private static partial class Log
    {
        [LoggerMessage(EventId = 3300, Level = LogLevel.Error, Message = "Failed to preview import file {FileName}")]
        public static partial void PreviewFailed(ILogger logger, string fileName, Exception exception);

        [LoggerMessage(EventId = 3301, Level = LogLevel.Error, Message = "Import failed for table {TableName}")]
        public static partial void ImportFailed(ILogger logger, string tableName, Exception exception);

        [LoggerMessage(EventId = 3302, Level = LogLevel.Warning, Message = "Failed to update upload progress for {UploadId}")]
        public static partial void ProgressUpdateFailed(ILogger logger, string uploadId, Exception exception);

        [LoggerMessage(EventId = 3303, Level = LogLevel.Warning, Message = "Failed to cleanup cancelled import resources for {UploadId}")]
        public static partial void CleanupFailed(ILogger logger, string uploadId, Exception exception);

        [LoggerMessage(EventId = 3304, Level = LogLevel.Warning, Message = "Cloud upload failed for import file {FileName}: {FailureReason}")]
        public static partial void CloudUploadFailed(ILogger logger, string fileName, string failureReason);

        [LoggerMessage(EventId = 3305, Level = LogLevel.Error, Message = "Failed to rebuild published feature snapshot after importing table {TableName}")]
        public static partial void SnapshotRefreshFailed(ILogger logger, string tableName, Exception exception);

        [LoggerMessage(EventId = 3308, Level = LogLevel.Warning, Message = "Coordinate-system catalog lookup failed")]
        public static partial void CoordinateSystemCatalogFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 3307, Level = LogLevel.Warning, Message = "Failed to record the object-store import audit event")]
        public static partial void AuditRecordFailed(ILogger logger, Exception exception);
    }

    private static string? ReadLineageHeader(HttpContext context, string name)
        => context.Request.Headers.TryGetValue(name, out var values) && values.Count > 0
            ? values[0]
            : null;

}

internal sealed record FileFormatsResponse
{
    public required string[] SupportedExtensions { get; init; }
    public required Dictionary<string, string> FormatDescriptions { get; init; }
}

internal sealed record BackgroundImportResponse
{
    public required string JobId { get; init; }

    public required string Message { get; init; }

    public required string StatusUrl { get; init; }

    public required string CancelUrl { get; init; }

    public string? UploadId { get; init; }

    public string? OperationInstanceId { get; init; }
    public string? CorrelationId { get; init; }
    public string? AuditId { get; init; }
    public string? ProposalId { get; init; }
}

internal sealed record PreviewUrlImportRequest
{
    public required string SourceUrl { get; init; }
    public string? FileName { get; init; }
}

internal sealed record ImportUrlImportRequest
{
    public required string SourceUrl { get; init; }
    public string? FileName { get; init; }
    public required string TableName { get; init; }
    public string? TargetSchema { get; init; }
    public int? SourceSrid { get; init; }
    public int? DatumTransformationWkid { get; init; }
    public string? DatumTransformationName { get; init; }
    public double? CoordinateEpoch { get; init; }
    public int? TargetSrid { get; init; }
    public ImportUploadLoadMode LoadMode { get; init; } = ImportUploadLoadMode.CreateOnly;
    public string? KeyField { get; init; }
    public bool ForceBackground { get; init; }
    public bool TrackProgress { get; init; }
}

internal sealed record StagedImportFile
{
    public required string FileName { get; init; }
    public string? ContentType { get; init; }

    // Within-request staging scratch file (honua-import-staging-* under the temp path). This is
    // transient local scratch only (ADR-0060): it is read and deleted inside the same HTTP
    // request. Durable, cross-request handoff to a background worker goes through the shared
    // object store (ICloudFileStorage / ImportRequest.CloudFileId), never this local path.
    public required string LocalFilePath { get; init; }
    public long SizeBytes { get; init; }
}

internal sealed record ImportExecutionRequest
{
    public required StagedImportFile File { get; init; }
    public required string TableName { get; init; }
    public string SourceKind { get; init; } = "file";
    public string? SourceUrl { get; init; }
    public string? UploadId { get; init; }
    public string? AppendOnceId { get; init; }
    public string? TargetSchema { get; init; }
    public int? SourceSrid { get; init; }
    public string? SourceLayer { get; init; }
    public string? CsvEncoding { get; init; }
    public string? LongitudeColumn { get; init; }
    public string? LatitudeColumn { get; init; }
    public int? DatumTransformationWkid { get; init; }
    public string? DatumTransformationName { get; init; }
    public double? CoordinateEpoch { get; init; }
    public int? TargetSrid { get; init; }
    public ImportLoadMode LoadMode { get; init; } = ImportLoadMode.CreateOnly;
    public string? KeyField { get; init; }
    public bool ForceBackground { get; init; }
    public bool TrackProgress { get; init; }
}

internal sealed record MultipartImportParseResult
{
    public ImportExecutionRequest? Request { get; init; }
    public string? ErrorMessage { get; init; }
    public int? StatusCode { get; init; }

    public static MultipartImportParseResult Success(ImportExecutionRequest request)
        => new() { Request = request };

    public static MultipartImportParseResult Failure(string errorMessage, int statusCode)
        => new() { ErrorMessage = errorMessage, StatusCode = statusCode };
}

internal sealed record RemoteImportDownloadResult
{
    public StagedImportFile? File { get; init; }
    public string? ErrorMessage { get; init; }
    public int? StatusCode { get; init; }

    public static RemoteImportDownloadResult Success(StagedImportFile file)
        => new() { File = file };

    public static RemoteImportDownloadResult Failure(string errorMessage, int statusCode)
        => new() { ErrorMessage = errorMessage, StatusCode = statusCode };
}

internal sealed record CloudUploadStageResult
{
    public bool Success { get; init; }
    public string? CloudFileId { get; init; }
    public string? UploadId { get; init; }
    public string? ErrorMessage { get; init; }
}


internal sealed record CancelUploadResponse
{
    public required string UploadId { get; init; }

    public required string Message { get; init; }
}

internal sealed record ActiveUploadsResponse
{
    public required UploadProgress[] Uploads { get; init; }
}

internal sealed record ActiveImportJobsResponse
{
    public required ImportProgress[] Jobs { get; init; }
}

internal sealed record CancelImportJobResponse
{
    public required string JobId { get; init; }

    public required string Message { get; init; }
}
