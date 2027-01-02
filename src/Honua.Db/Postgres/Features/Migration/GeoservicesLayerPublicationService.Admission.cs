// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

// The refusals a publication would meet, raised while the import can still leave the table as it was.
internal sealed partial class GeoservicesLayerPublicationService
{
    internal sealed record IntendedLayer(GeoservicesImportRequest Request, string Schema, GeoservicesLayerInfo Source)
    {
        public bool SupportsAttachments { get; init; }
    }

    // New rows that have not replaced the target table yet.
    internal sealed record StagedLayer(IntendedLayer Layer, PublishedImportLayers.Table Target, string StagingTable);

    public void RequirePublisher(GeoservicesImportRequest request)
    {
        if (!request.AutoPublish)
        {
            return;
        }

        if (_layerPublishingService is null)
        {
            throw PublicationRefused("no layer publishing service is registered for this server.");
        }

        if (string.IsNullOrWhiteSpace(request.ServiceName))
        {
            throw PublicationRefused("no target service name was supplied. Name a service, or set autoPublish to false.");
        }
    }

    public Task RequireLayerCanBePublishedAsync(string connectionString, IntendedLayer layer, CancellationToken cancellationToken)
        => RefuseUnpublishableAsync(layer, publishRequest =>
            _layerPublishingService!.RequireImportCanBePublishedAsync(connectionString, publishRequest, cancellationToken));

    public async Task RequireReplacedRowsCanBeServedAsync(NpgsqlTransaction transaction, StagedLayer staged, CancellationToken cancellationToken)
    {
        var scope = new ImportCommitScope
        {
            Transaction = transaction,
            Schema = staged.Target.Schema,
            PhysicalTable = staged.Target.Name,
            StagingTable = staged.StagingTable,
            FeatureCount = 0,
            ReplacesExistingTable = true
        };
        var (request, _, source) = staged.Layer;
        var replacement = new ImportReplacementContract.Replacement(
            staged.Target, staged.StagingTable, GeoservicesImportService.ResolveTargetSrid(request.TargetSrid, source));
        IReadOnlyList<string> problems;
        if (request.AutoPublish)
        {
            await RefuseUnpublishableAsync(staged.Layer, publishRequest =>
                _layerPublishingService!.RequireImportedTableCanBePublishedAsync(scope, publishRequest, cancellationToken)).ConfigureAwait(false);
            problems = await ImportReplacementContract.DescribeProblemsOfRepublishedLayersAsync(transaction, replacement, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            problems = await DescribeBrokenLayersAsync(scope, replacement, cancellationToken).ConfigureAwait(false);
        }

        if (problems.Count > 0)
        {
            throw new GeoservicesImportAbortedException(
                $"The layers published from table '{request.TableName}' cannot serve the new rows, so the existing table was kept: "
                + string.Join("; ", problems))
            {
                ErrorCode = ImportValidationErrorCodes.PublicationRefused
            };
        }
    }

    public async Task RequirePublishedLayersAccessibleAsync(
        NpgsqlTransaction transaction, StagedLayer staged, CancellationToken cancellationToken)
    {
        if (_layerPublishingService is null)
        {
            return;
        }

        var scope = new ImportCommitScope
        {
            Transaction = transaction,
            Schema = staged.Target.Schema,
            PhysicalTable = staged.Target.Name,
            StagingTable = staged.StagingTable,
            FeatureCount = 0,
            ReplacesExistingTable = true
        };
        try
        {
            await _layerPublishingService.RequirePublishedLayersAccessibleAsync(scope, cancellationToken).ConfigureAwait(false);
        }
        catch (LayerPublishingException ex)
        {
            throw new GeoservicesImportAbortedException(
                $"The layers published from table '{staged.Layer.Request.TableName}' cannot serve the new rows, so the existing table was kept: {ex.Message}")
            {
                ErrorCode = ImportValidationErrorCodes.PublicationRefused
            };
        }
    }

    private async Task<IReadOnlyList<string>> DescribeBrokenLayersAsync(
        ImportCommitScope scope, ImportReplacementContract.Replacement replacement, CancellationToken cancellationToken)
    {
        try
        {
            if (_layerPublishingService is not null)
            {
                await _layerPublishingService.RequirePublishedLayersAccessibleAsync(scope, cancellationToken).ConfigureAwait(false);
            }

            return await ImportReplacementContract.DescribeProblemsAsync(
                (NpgsqlTransaction)scope.Transaction, replacement, cancellationToken).ConfigureAwait(false);
        }
        catch (LayerPublishingException ex)
        {
            return [ex.Message];
        }
    }

    // An import that does not publish still replaced the rows that layers published earlier read. Those rows are
    // committed, so cancelling the import does not stop the refresh.
    public async Task RefreshLayersOfReplacedTableAsync(ReplacedTable replaced)
    {
        if (_layerPublishingService is null)
        {
            return;
        }

        try
        {
            await RemapReplacedTableAttachmentsAsync(replaced, CancellationToken.None).ConfigureAwait(false);
            await RefreshReplacedTableAsync(replaced, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LayersNotRefreshed(_logger, replaced.Table, ex);
            throw new GeoservicesImportAbortedException(ImportFailureCodes.PublishedLayerNotRefreshedMessage)
            {
                ErrorCode = ImportFailureCodes.PublishedLayerNotRefreshed
            };
        }
    }

    // The replacement rows are committed, so a publication that is cancelled or fails must still leave the layers
    // that already read the table on those rows. No retry of the job repairs them later.
    public async Task<PublishedLayerSummary?> PublishOrRefreshReplacedTableAsync(
        ReplacedTable? replaced, Func<Task<PublishedLayerSummary?>> publish)
    {
        PublishedLayerSummary? published = null;
        try
        {
            published = await publish().ConfigureAwait(false);
            return published;
        }
        finally
        {
            if (published is null && replaced is not null)
            {
                await RefreshAfterFailedPublicationAsync(replaced).ConfigureAwait(false);
            }
        }
    }

    private async Task RefreshAfterFailedPublicationAsync(ReplacedTable replaced)
    {
        try
        {
            await RefreshLayersOfReplacedTableAsync(replaced).ConfigureAwait(false);
        }
        catch (GeoservicesImportAbortedException ex)
        {
            replaced.Warnings?.Add(ex.Message);
        }
    }

    private static async Task RefuseUnpublishableAsync(IntendedLayer layer, Func<LayerPublishRequest, Task> admit)
    {
        if (!layer.Request.AutoPublish)
        {
            return;
        }

        try
        {
            await admit(BuildPublishRequest(layer)).ConfigureAwait(false);
        }
        catch (LayerPublishingException ex)
        {
            throw PublicationRefused(ex.Message);
        }
    }

    private static GeoservicesImportAbortedException PublicationRefused(string reason)
        => new($"The layer cannot be published, so nothing was imported: {reason}")
        {
            ErrorCode = ImportValidationErrorCodes.PublicationRefused
        };
}
