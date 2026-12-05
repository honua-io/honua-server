// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
    internal const string BareShapefileMessage = "Shapefile uploads must be a .zip containing .shp and .dbf files.";

    private static async Task<IFormCollection?> TryReadPreviewFormAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Preview requires a multipart/form-data request.",
                StatusCodes.Status415UnsupportedMediaType);
            return null;
        }

        // The preview owns its multipart limits: the file may be as large as an upload and is staged to disk, while
        // ordinary form fields keep the upload reader's field cap.
        context.Features.Set<IFormFeature>(new FormFeature(context.Request, new FormOptions
        {
            MultipartBodyLengthLimit = ResolveMaxImportBytes(context.RequestServices),
            ValueLengthLimit = MultipartParsingHelpers.MaxFormFieldBytes
        }));
        try
        {
            return await context.Request.ReadFormAsync(cancellationToken);
        }
        catch (Exception ex) when (MultipartBodyFailure.IsMalformedBody(ex))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                MultipartBodyFailure.MessageFor(ex),
                MultipartBodyFailure.StatusCodeFor(ex));
            return null;
        }
    }

    private sealed record PreviewFileProblem(string Message, int StatusCode);

    private static async Task<PreviewFileProblem?> FindPreviewFileProblemAsync(
        IServiceProvider services, IFormFile file, CancellationToken cancellationToken)
    {
        if (file.Length == 0)
        {
            return new PreviewFileProblem("File is empty", StatusCodes.Status400BadRequest);
        }

        var securityOptions = services.GetRequiredService<IOptions<FileUploadSecurityOptions>>().Value;
        var validation = await FileUploadSecurity.ValidateFileAsync(
            file, ResolveMaxImportBytes(services), securityOptions.MaxSecurityScanSizeBytes, cancellationToken);
        if (!validation.IsValid)
        {
            return new PreviewFileProblem(validation.ErrorMessage ?? "File validation failed", StatusCodes.Status400BadRequest);
        }

        var safeFileName = FileUploadSecurity.SanitizeFileName(file.FileName);
        var extension = Path.GetExtension(safeFileName);
        if (string.Equals(extension, ".shp", StringComparison.OrdinalIgnoreCase))
        {
            return new PreviewFileProblem(BareShapefileMessage, StatusCodes.Status400BadRequest);
        }

        var importService = services.GetRequiredService<IFileImportService>();
        if (importService.DetectFormat(safeFileName) is not { } format)
        {
            return new PreviewFileProblem($"Unsupported file format: {extension}", StatusCodes.Status400BadRequest);
        }

        return importService.Limits.FitsInMemoryBoundReader(format, file.Length)
            ? null
            : new PreviewFileProblem(importService.Limits.InMemoryLimitMessage(format), StatusCodes.Status413PayloadTooLarge);
    }

    // Uploads and previews are received on RequestAborted at the client's pace. The request-timeout budget
    // applies to the inline import of a small file and, starting once the file is received, to reading a
    // preview's sample. URL downloads keep the budget, because the outbound client stops timing a response
    // once its headers arrive.
    private static bool IsCancelledOrTimedOut(HttpContext context)
        => TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested;

    private static TimeSpan ResolveRequestTimeout(IServiceProvider services)
        => services.GetService<IOptions<LimitsOptions>>()?.Value.Connections.RequestTimeout
            ?? new ConnectionLimits().RequestTimeout;

    // One ceiling for every staged upload or download: the same value the request-body limit enforces.
    private static long ResolveMaxImportBytes(IServiceProvider services)
        => services.GetService<IOptions<LimitsOptions>>()?.Value.Imports.MaxImportSize
            ?? new ImportSizeLimits().MaxImportSize;

    private static MultipartImportParseResult RejectedUpload(Exception ex)
        => ex is ImportSourceRejectedException rejected
            ? MultipartImportParseResult.Failure(rejected.Message, rejected.StatusCode)
            : MultipartImportParseResult.Failure(MultipartBodyFailure.MessageFor(ex), MultipartBodyFailure.StatusCodeFor(ex));

    private static void EnsureReadableFormat(IFileImportService importService, string safeFileName, long sizeBytes)
    {
        SupportedFileFormat format = importService.DetectFormat(safeFileName)
            ?? throw new ImportSourceRejectedException($"Unsupported file format: {Path.GetExtension(safeFileName)}");
        if (!importService.Limits.FitsInMemoryBoundReader(format, sizeBytes))
        {
            throw ImportSourceRejectedException.TooLarge(importService.Limits.InMemoryLimitMessage(format));
        }
    }
}
