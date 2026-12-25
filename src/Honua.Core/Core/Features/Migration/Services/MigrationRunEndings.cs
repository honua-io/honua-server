// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

internal static class MigrationRunEndings
{
    // Has no effect on a run that never started or already ended.
    public static Task EndImportRunAsync(this IMigrationRunCatalog runs, string jobId, MigrationRunStatus status)
        => runs.RecordCompletedAsync(
            GeoServerImportProgress.MigrationRunIdFor(jobId),
            status,
            DateTimeOffset.UtcNow,
            evidencePackRef: null,
            evidencePackFingerprint: null,
            evidencePackBody: null,
            statusNote: status == MigrationRunStatus.Cancelled
                ? "The import was cancelled."
                : "The import stopped before it completed.",
            CancellationToken.None);
}
