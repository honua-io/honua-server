// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private async Task DiscardUnpublishedCopyAsync(
        MigrationApplyPlanStep step, MigrationFeatureCopyRequest copyRequest, CancellationToken cancellationToken)
    {
        try
        {
            await _catalogWriter!.DiscardFeatureCopyAsync(
                    _connectionProvider.GetConnectionString(), copyRequest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Log.ApplyStepFailed(_logger, "feature-copy-discard", step.SourceId, ex);
        }
    }

    private static string DescribeMissingResource(string table, MigrationFeatureCopyOutcome? copy)
        => copy?.Status is MigrationFeatureCopyStatus.Copied or MigrationFeatureCopyStatus.AlreadyApplied
            ? $"The copy {table} was not published because a catalog resource that the layer depends on was not found for this publication scope."
            : $"The source table {table} was not found in the target Honua database.";

    // A copy from an earlier run is kept, because it may have been edited since.
    private static string DescribeRefusedTable(string table, MigrationFeatureCopyOutcome? copy, string reason)
        => copy?.Status switch
        {
            MigrationFeatureCopyStatus.Copied =>
                $"The copy {table} was not published: {reason} Correct the source table and import again to copy it again.",
            MigrationFeatureCopyStatus.AlreadyApplied =>
                $"The existing copy {table} was not published: {reason} Correct the copy and import again, or drop it and import again to copy the source table.",
            _ => $"Table {table} was not published: {reason} Correct the table and import again."
        };
}
