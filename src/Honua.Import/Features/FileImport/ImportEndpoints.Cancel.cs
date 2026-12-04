// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Infrastructure.Helpers;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
    // A job whose import has returned can no longer be cancelled; saying so, with its status, beats claiming it does not exist.
    private static async Task WriteCancelRefusedAsync(HttpContext context, IImportJobService jobService, string jobId)
    {
        var progress = await jobService.GetProgressAsync(jobId, context.RequestAborted).ConfigureAwait(false);
        if (progress is not null)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                $"Import job can no longer be cancelled (status: {progress.Status}).",
                StatusCodes.Status409Conflict);
            return;
        }

        await AdminResponseWriter.WriteErrorAsync(context, "Import job not found", StatusCodes.Status404NotFound);
    }
}
