// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Helpers;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
    // A finished job cannot be cancelled; saying so, with its final status, beats claiming it does not exist.
    private static async Task WriteCancelRefusedAsync(HttpContext context, IImportJobService jobService, string jobId)
    {
        var progress = await jobService.GetProgressAsync(jobId, context.RequestAborted).ConfigureAwait(false);
        if (progress?.Status is ImportStatus.Completed or ImportStatus.Failed or ImportStatus.Cancelled)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                $"Import job has already finished (status: {progress.Status}); it can no longer be cancelled.",
                StatusCodes.Status409Conflict);
            return;
        }

        await AdminResponseWriter.WriteErrorAsync(context, "Import job not found", StatusCodes.Status404NotFound);
    }
}
