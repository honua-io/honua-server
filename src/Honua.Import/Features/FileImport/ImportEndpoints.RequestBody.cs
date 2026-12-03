// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.Options;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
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

    // Uploads are staged on RequestAborted at the client's pace; the request-timeout budget applies
    // only to the inline import of a small file. URL downloads keep the budget, because the
    // outbound client stops timing a response once its headers arrive.
    private static bool IsCancelledOrTimedOut(HttpContext context)
        => TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested;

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
            throw ImportSourceRejectedException.TooLarge(
                $"{format} files are parsed whole in memory and are limited to {importService.Limits.MaxMemoryBytes:N0} bytes. Convert the file to GeoJSON, GeoPackage or another streaming format.");
        }
    }
}
