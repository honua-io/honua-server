// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Honua.Import.FileImport;
using Honua.Core.Features.Security;

namespace Honua.Import.RasterImport;

internal static partial class RasterImportEndpoints
{
    private const string InvalidRasterImportRequestMessage = "Raster import request is invalid.";
    private const int MaxSidecarFileSizeBytes = 64 * 1024;
    internal const int LayerBusyRetryAfterSeconds = 10;
    private static readonly TimeSpan _interactiveLayerBusyWait = TimeSpan.FromSeconds(5);

    internal sealed class RasterImportEndpointsLog
    {
    }

    public static void MapRasterImportEndpoints(
        this WebApplication app,
        IReadOnlyList<IAdminHttpOperationDefinition>? definitions = null)
    {
        var v1Group = app.MapGroup("/api/v{version:apiVersion}/admin/import/raster")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Raster Import")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = v1Group.MapPost("/", HandleImportRaster)
            .WithName("ImportRasterV1")
            .WithSummary("Import a raster file (GeoTIFF, PNG world-file, JPEG world-file) into PostGIS")
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .DisableAntiforgery();

        _ = v1Group.MapGet("/formats", HandleGetRasterFormats)
            .WithName("GetRasterFormatsV1")
            .WithSummary("Get supported raster file formats");

        _ = v1Group.MapDelete("/{rasterId:long}", HandleDeleteRaster)
            .WithName("DeleteRasterV1")
            .WithSummary("Delete an imported raster and its dependent statistics/tiles");

        _ = v1Group.MapPatch("/{rasterId:long}", HandleUpdateRaster)
            .WithName("UpdateRasterV1")
            .WithSummary("Update an imported raster's name, description, or acquisition date")
            .DisableAntiforgery();

        MapStagedRasterImportEndpoints(v1Group, definitions);
    }

    private static async Task<IResult> HandleDeleteRaster(long rasterId, HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var store = context.RequestServices.GetRequiredService<IRasterStore>();

        var layerId = await store.GetRasterLayerIdAsync(rasterId, cancellationToken);
        if (layerId is null)
        {
            return Results.NotFound();
        }

        var deleted = await store.DeleteRasterAsync(layerId.Value, rasterId, cancellationToken);
        if (!deleted)
        {
            return Results.NotFound();
        }

        var cacheInvalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (cacheInvalidator != null)
        {
            await cacheInvalidator.InvalidateStorageLayerAsync(layerId.Value, cancellationToken);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> HandleUpdateRaster(
        long rasterId,
        UpdateRasterRequest request,
        HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var store = context.RequestServices.GetRequiredService<IRasterStore>();

        if (request is null)
        {
            return Results.BadRequest("Request body is required.");
        }

        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest("'name' must be non-empty when provided.");
        }

        // PATCH semantics: a property present in the body is applied; absent (null) is left
        // unchanged. To clear the description or acquisition date, send the sentinel empty string
        // (description) or the empty string (acquisitionDate), which maps to a null column value.
        Optional<DateTimeOffset?> acquisitionUpdate = Optional.Unset<DateTimeOffset?>();
        if (request.AcquisitionDate is { } rawAcquisition)
        {
            if (string.IsNullOrWhiteSpace(rawAcquisition))
            {
                acquisitionUpdate = Optional.Of<DateTimeOffset?>(null);
            }
            else if (DateTimeOffset.TryParse(
                rawAcquisition, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                acquisitionUpdate = Optional.Of<DateTimeOffset?>(parsed);
            }
            else
            {
                return Results.BadRequest("'acquisitionDate' must be a valid ISO 8601 timestamp.");
            }
        }

        var update = new RasterMetadataUpdate
        {
            Name = request.Name,
            Description = request.Description is null
                ? Optional.Unset<string?>()
                : Optional.Of<string?>(request.Description.Length == 0 ? null : request.Description),
            AcquisitionDate = acquisitionUpdate,
        };

        if (!update.HasAnyChange)
        {
            return Results.BadRequest("At least one of 'name', 'description', or 'acquisitionDate' must be provided.");
        }

        var layerId = await store.GetRasterLayerIdAsync(rasterId, cancellationToken);
        if (layerId is null)
        {
            return Results.NotFound();
        }

        var updated = await store.UpdateRasterMetadataAsync(layerId.Value, rasterId, update, cancellationToken);
        if (updated is not { } info)
        {
            return Results.NotFound();
        }

        var cacheInvalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (cacheInvalidator != null)
        {
            await cacheInvalidator.InvalidateStorageLayerAsync(layerId.Value, cancellationToken);
        }

        var response = new RasterMetadataResponse
        {
            RasterId = info.Id,
            LayerId = info.LayerId,
            Name = info.Name,
            AcquisitionDate = info.AcquisitionDate,
            ModifiedAt = info.ModifiedAt,
        };
        return Results.Json(response, RasterImportJsonContext.Default.RasterMetadataResponse);
    }

    private static async Task HandleGetRasterFormats(HttpContext context)
    {
        var importService = context.RequestServices.GetRequiredService<IRasterImportService>();
        var extensions = importService.GetSupportedExtensions();
        var formatDescriptions = new Dictionary<string, string>
        {
            [".tif"] = "GeoTIFF - Georeferenced TIFF with embedded CRS and geotransform",
            [".tiff"] = "GeoTIFF - Georeferenced TIFF with embedded CRS and geotransform",
            [".png"] = "PNG with world file (.pgw) - Requires sidecar georeferencing",
            [".jpg"] = "JPEG with world file (.jgw) - Requires sidecar georeferencing",
            [".jpeg"] = "JPEG with world file (.jgw) - Requires sidecar georeferencing"
        };

        var response = new RasterFormatsResponse
        {
            SupportedExtensions = extensions,
            FormatDescriptions = formatDescriptions.Where(kv => extensions.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value)
        };

        var result = Results.Json(response, RasterImportJsonContext.Default.RasterFormatsResponse);
        await result.ExecuteAsync(context);
    }

    private static async Task HandleImportRaster(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var importService = context.RequestServices.GetRequiredService<IRasterImportService>();
        // ST_FromGDALRaster accepts one binary parameter and therefore creates both a managed
        // byte[] and an Npgsql parameter copy. Keep this legacy direct path under a hard safety
        // ceiling even when the general synchronous-import limit is configured higher. Larger
        // rasters belong on the durable staged-import pipeline.
        var configuredSyncLimit = context.RequestServices
            .GetRequiredService<IOptions<LimitsOptions>>()
            .Value.Imports.MaxSyncImportSize;
        var maxFileSizeBytes = Math.Min(
            configuredSyncLimit,
            FileSizeConstants.MaxDirectRasterImportSize);

        // Raster files are validated via TIFF header magic-byte checks and size limits
        // rather than the generic FileUploadSecurity content scanner (which targets vector/text formats).
        var parseResult = await ParseRasterMultipartUploadAsync(
            context, importService, maxFileSizeBytes, cancellationToken);

        if (parseResult.ErrorMessage != null)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context, parseResult.ErrorMessage, parseResult.StatusCode ?? StatusCodes.Status400BadRequest);
            return;
        }

        try
        {
            var request = parseResult.Request!;
            await ImportIdempotency.RunAsync(context, new ImportIdempotentCall
            {
                Operation = "raster",
                ComputeFingerprint = () => ImportRequestFingerprint.ComputeAsync(
                    new ImportFingerprintSource { FilePath = request.FilePath, Options = DescribeRasterOptions(request) },
                    cancellationToken),
                Execute = _ => ImportParsedRasterAsync(context, request, cancellationToken),
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RasterStorageUnavailableException ex)
        {
            // The service has logged it; the message names the operator action, not internals.
            await AdminResponseWriter.WriteErrorAsync(
                context, ex.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException or FileNotFoundException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<RasterImportEndpointsLog>>();
            Log.ImportFailed(logger, parseResult.Request?.FileName ?? "unknown", ex);
            await AdminResponseWriter.WriteErrorAsync(
                context, InvalidRasterImportRequestMessage, StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: this is the endpoint's last-resort boundary; any unexpected
        // failure not already handled above must be mapped to a generic 500 rather than
        // propagating raw exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<RasterImportEndpointsLog>>();
            Log.ImportFailed(logger, parseResult.Request?.FileName ?? "unknown", ex);
            await AdminResponseWriter.WriteErrorAsync(
                context, "Raster import failed", StatusCodes.Status500InternalServerError);
        }
        finally
        {
            MultipartParsingHelpers.TryDeleteFile(parseResult.Request?.FilePath);
        }
    }

    private static async Task ImportParsedRasterAsync(HttpContext context, RasterImportRequest request, CancellationToken cancellationToken)
    {
        var importService = context.RequestServices.GetRequiredService<IRasterImportService>();
        var result = await importService.ImportAsync(request, CreateProgressReporter(context), cancellationToken);
        if (!result.Success)
        {
            if (result.FailureKind == RasterImportFailureKind.LayerBusy)
            {
                context.Response.Headers.RetryAfter = LayerBusyRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            }

            await AdminResponseWriter.WriteErrorAsync(
                context, result.ErrorMessage ?? "Raster import failed", StatusCodeFor(result.FailureKind));
            return;
        }

        ImportIdempotency.FinishDespiteDisconnect(context);

        var cacheInvalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (cacheInvalidator != null)
        {
            await cacheInvalidator.InvalidateStorageLayerAsync(request.LayerId, CancellationToken.None);
        }

        await Results.Json(result, RasterImportJsonContext.Default.RasterImportResult).ExecuteAsync(context);
    }

    internal static int StatusCodeFor(RasterImportFailureKind kind) => kind switch
    {
        RasterImportFailureKind.LayerNotFound => StatusCodes.Status404NotFound,
        RasterImportFailureKind.UnsupportedContent => StatusCodes.Status415UnsupportedMediaType,
        RasterImportFailureKind.TooLarge => StatusCodes.Status413PayloadTooLarge,
        RasterImportFailureKind.LayerBusy => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status422UnprocessableEntity,
    };

    // Progress goes to the universal progress store when one is registered.
    private static Progress<RasterImportProgress>? CreateProgressReporter(HttpContext context)
    {
        var progressStore = context.RequestServices.GetService<IUniversalProgressStore>();
        if (progressStore == null)
        {
            return null;
        }

        var progressLogger = context.RequestServices.GetRequiredService<ILogger<RasterImportEndpointsLog>>();
        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        return new Progress<RasterImportProgress>(p => _ = ReportProgressAsync(p with { TenantId = tenantId }));

        async Task ReportProgressAsync(RasterImportProgress p)
        {
            try
            {
                await progressStore.SetProgressAsync(p.OperationId, p, TimeSpan.FromHours(1), CancellationToken.None);
            }
            // Intentionally generic: this is a fire-and-forget progress update; a failure to
            // persist progress must not fail or interrupt the underlying raster import.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.ProgressUpdateFailed(progressLogger, p.OperationId, ex);
            }
        }
    }

    private static (string Name, string? Value)[] DescribeRasterOptions(RasterImportRequest request) =>
    [
        ("layerId", request.LayerId.ToString(CultureInfo.InvariantCulture)),
        ("name", request.Name),
        ("description", request.Description),
        ("fileName", request.FileName),
        ("format", request.Format.ToString()),
        ("srid", request.Srid?.ToString(CultureInfo.InvariantCulture)),
        ("worldFile", request.WorldFileContent),
        ("prjFile", request.PrjFileContent),
        ("acquisitionDate", request.AcquisitionDate?.ToString("O", CultureInfo.InvariantCulture)),
        ("tileZoomLevels", string.Join(',', request.TileZoomLevels)),
        ("overviewFactors", string.Join(',', request.OverviewFactors)),
    ];

    // =============================================================================
    // Multipart parsing
    // =============================================================================

    private static async Task<RasterImportParseResult> ParseRasterMultipartUploadAsync(
        HttpContext context,
        IRasterImportService importService,
        long maxFileSizeBytes,
        CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType))
        {
            return RasterImportParseResult.Failure("Invalid multipart content type.", StatusCodes.Status400BadRequest);
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (!MultipartBodyFailure.IsUsableBoundary(boundary))
        {
            return RasterImportParseResult.Failure(MultipartBodyFailure.InvalidBoundaryMessage, StatusCodes.Status400BadRequest);
        }

        var reader = new MultipartReader(boundary, context.Request.Body);
        var fields = new RasterImportFields();
        string? stagedFilePath = null;
        string? stagedFileName = null;
        string? worldFileContent = null;
        string? prjFileContent = null;
        var sectionCount = 0;
        var totalFormFieldBytes = 0;

        try
        {
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(cancellationToken)) != null)
            {
                if (++sectionCount > MultipartParsingHelpers.MaxMultipartSections)
                {
                    MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                    return RasterImportParseResult.Failure(
                        MultipartParsingHelpers.TooManySectionsMessage,
                        StatusCodes.Status400BadRequest);
                }

                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var contentDisposition))
                {
                    continue;
                }

                var fieldName = HeaderUtilities.RemoveQuotes(contentDisposition.Name).Value;

                if (MultipartParsingHelpers.HasFileContentDisposition(contentDisposition))
                {
                    var fileName = MultipartParsingHelpers.ResolveFileName(contentDisposition);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        continue;
                    }

                    var safeFileName = FileUploadSecurity.SanitizeFileName(fileName);
                    var extension = Path.GetExtension(safeFileName).ToLowerInvariant();

                    // Route sidecar files to string content (bounded read — these are tiny text files)
                    if (extension is ".pgw" or ".jgw" or ".tfw" or ".wld")
                    {
                        worldFileContent = await MultipartParsingHelpers.ReadBoundedSectionStringAsync(
                            section, MaxSidecarFileSizeBytes, cancellationToken, "Sidecar file");
                        continue;
                    }

                    if (extension == ".prj")
                    {
                        prjFileContent = await MultipartParsingHelpers.ReadBoundedSectionStringAsync(
                            section, MaxSidecarFileSizeBytes, cancellationToken, "Sidecar file");
                        continue;
                    }

                    // Primary raster file
                    if (stagedFilePath != null)
                    {
                        MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                        return RasterImportParseResult.Failure("Only one primary raster file is supported per request.", StatusCodes.Status400BadRequest);
                    }

                    var format = importService.DetectFormat(safeFileName);
                    if (format == null)
                    {
                        return RasterImportParseResult.Failure(
                            $"Unsupported raster format: {extension}. Supported: .tif, .tiff, .png, .jpg, .jpeg",
                            StatusCodes.Status400BadRequest);
                    }

                    stagedFilePath = await StageRasterFileAsync(section.Body, safeFileName, maxFileSizeBytes, cancellationToken);
                    stagedFileName = safeFileName;
                    continue;
                }

                if (MultipartParsingHelpers.HasFormDataContentDisposition(contentDisposition) && !string.IsNullOrWhiteSpace(fieldName))
                {
                    if (fields.ContainsField(fieldName))
                    {
                        MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                        return RasterImportParseResult.Failure(ImportRequestFields.RepeatedFieldMessage(fieldName), StatusCodes.Status400BadRequest);
                    }

                    if (!RasterImportFields.IsKnownField(fieldName))
                    {
                        MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                        return RasterImportParseResult.Failure(ImportRequestFields.UnknownFieldMessage(fieldName), StatusCodes.Status400BadRequest);
                    }

                    var remainingFormBytes = MultipartParsingHelpers.MaxTotalFormFieldBytes - totalFormFieldBytes;
                    if (remainingFormBytes <= 0)
                    {
                        MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                        return RasterImportParseResult.Failure(MultipartParsingHelpers.FormFieldsTooLargeMessage, StatusCodes.Status400BadRequest);
                    }

                    var (fieldValue, fieldBytes) = await MultipartParsingHelpers.ReadBoundedFormFieldAsync(
                        section,
                        remainingFormBytes,
                        cancellationToken);
                    totalFormFieldBytes += fieldBytes;
                    fields.Add(fieldName, fieldValue);
                }
            }

            if (fields.FindProblem() is { } fieldProblem)
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                return RasterImportParseResult.Failure(fieldProblem, StatusCodes.Status400BadRequest);
            }

            if (stagedFilePath == null || stagedFileName == null)
            {
                return RasterImportParseResult.Failure("Raster file is required.", StatusCodes.Status400BadRequest);
            }

            // Validate required fields
            if (!fields.Values.TryGetValue("layerId", out var layerIdStr) || !int.TryParse(layerIdStr, out var layerId))
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                return RasterImportParseResult.Failure("'layerId' is required and must be a valid integer.", StatusCodes.Status400BadRequest);
            }

            if (!fields.Values.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
            {
                MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                return RasterImportParseResult.Failure("'name' is required.", StatusCodes.Status400BadRequest);
            }

            var detectedFormat = importService.DetectFormat(stagedFileName)!.Value;
            int? srid = fields.Values.TryGetValue("srid", out var sridStr) && int.TryParse(sridStr, out var parsedSrid)
                ? parsedSrid
                : null;
            DateTimeOffset? acquisitionDate = null;
            if (fields.Values.TryGetValue("acquisitionDate", out var acquisitionDateRaw) &&
                !string.IsNullOrWhiteSpace(acquisitionDateRaw))
            {
                if (!DateTimeOffset.TryParse(acquisitionDateRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedAcquisitionDate))
                {
                    MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                    return RasterImportParseResult.Failure("'acquisitionDate' must be a valid ISO 8601 timestamp.", StatusCodes.Status400BadRequest);
                }

                acquisitionDate = parsedAcquisitionDate;
            }

            int[] tileZoomLevels = [0, 1, 2, 3, 4, 5, 6, 7, 8];
            if (fields.Values.TryGetValue("tileZoomLevels", out var zoomStr) && !string.IsNullOrWhiteSpace(zoomStr))
            {
                if (!TryParseTileZoomLevels(zoomStr, out tileZoomLevels, out var zoomError))
                {
                    MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
                    return RasterImportParseResult.Failure(zoomError, StatusCodes.Status400BadRequest);
                }
            }

            var request = new RasterImportRequest
            {
                LayerId = layerId,
                Name = name,
                Description = fields.Values.TryGetValue("description", out var desc) ? desc : null,
                FilePath = stagedFilePath,
                FileName = stagedFileName,
                Format = detectedFormat,
                Srid = srid,
                AcquisitionDate = acquisitionDate,
                WorldFileContent = worldFileContent,
                PrjFileContent = prjFileContent,
                TileZoomLevels = tileZoomLevels,
                LayerBusyWait = _interactiveLayerBusyWait
            };

            return RasterImportParseResult.Success(request);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
        {
            MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
            return RasterImportParseResult.Failure(InvalidRasterImportRequestMessage, StatusCodes.Status400BadRequest);
        }
        catch (IOException ex) when (MultipartBodyFailure.IsMalformedBody(ex))
        {
            MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
            return RasterImportParseResult.Failure(MultipartBodyFailure.MessageFor(ex), MultipartBodyFailure.StatusCodeFor(ex));
        }
        catch
        {
            MultipartParsingHelpers.TryDeleteFile(stagedFilePath);
            throw;
        }
    }

    internal static bool TryParseTileZoomLevels(string zoomStr, out int[] levels, out string error)
    {
        var tokens = zoomStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var parsed = new int[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!int.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed[i]))
            {
                levels = [];
                error = "'tileZoomLevels' must be a comma-separated list of integers (0-24).";
                return false;
            }
        }

        levels = parsed.Distinct().Order().ToArray();
        if (levels.Any(static z => z is < 0 or > 24))
        {
            error = "'tileZoomLevels' values must be between 0 and 24.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    // =============================================================================
    // File staging helpers
    // =============================================================================

    private static async Task<string> StageRasterFileAsync(
        Stream sourceStream,
        string safeFileName,
        long maxFileSizeBytes,
        CancellationToken cancellationToken)
    {
        // A GUID name directly under the temp path (no shared fixed directory another user could
        // pre-create) plus only the extension of the sanitized upload name; the copy creates it
        // exclusively and owner-only.
        var tempFilePath = PrivateTempFile.NewPath("honua-raster-", Path.GetExtension(safeFileName));

        try
        {
            var totalBytes = await MultipartParsingHelpers.CopyStreamToTempFileAsync(
                sourceStream, tempFilePath, maxFileSizeBytes, cancellationToken);

            if (totalBytes == 0)
            {
                MultipartParsingHelpers.TryDeleteFile(tempFilePath);
                throw new InvalidDataException("Raster file is empty.");
            }

            return tempFilePath;
        }
        catch
        {
            MultipartParsingHelpers.TryDeleteFile(tempFilePath);
            throw;
        }
    }


    // =============================================================================
    // Structured logging (source-generated)
    // =============================================================================

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 8800,
            Level = LogLevel.Error,
            Message = "Raster import failed: file={FileName}")]
        public static partial void ImportFailed(ILogger logger, string fileName, Exception ex);

        [LoggerMessage(
            EventId = 8801,
            Level = LogLevel.Warning,
            Message = "Raster import progress update failed: operationId={OperationId}")]
        public static partial void ProgressUpdateFailed(ILogger logger, string operationId, Exception ex);
    }

    // =============================================================================
    // Response/result models
    // =============================================================================

    internal sealed record RasterFormatsResponse
    {
        public required string[] SupportedExtensions { get; init; }

        public required Dictionary<string, string> FormatDescriptions { get; init; }
    }

    public sealed record UpdateRasterRequest
    {
        public string? Name { get; init; }

        public string? Description { get; init; }

        public string? AcquisitionDate { get; init; }
    }

    public sealed record RasterMetadataResponse
    {
        public required long RasterId { get; init; }

        public required int LayerId { get; init; }

        public required string Name { get; init; }

        public DateTimeOffset? AcquisitionDate { get; init; }

        public DateTimeOffset? ModifiedAt { get; init; }
    }

    private sealed record RasterImportParseResult
    {
        public RasterImportRequest? Request { get; init; }
        public string? ErrorMessage { get; init; }
        public int? StatusCode { get; init; }

        public static RasterImportParseResult Success(RasterImportRequest request) => new() { Request = request };

        public static RasterImportParseResult Failure(string errorMessage, int statusCode) =>
            new() { ErrorMessage = errorMessage, StatusCode = statusCode };
    }
}
