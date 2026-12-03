// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;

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
}
