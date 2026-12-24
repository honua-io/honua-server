// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class ImportDatasetJobExecutor
{
    private async Task<JobExecutionResult?> RefuseBeforeImportAsync(
        PublicationAdmission admission, (string ConnectionString, string OperationId) job, CancellationToken cancellationToken)
    {
        try
        {
            await admission.RequireBeforeImportAsync(job.ConnectionString, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (LayerPublishingException ex)
        {
            Log.PublishRefusedBeforeImport(_logger, job.OperationId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} was refused before importing: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.PublishRefusedBeforeImport(_logger, job.OperationId, ex);
            return JobExecutionResult.Failed(
                $"{HandledProcessId} failed before importing: the target connection could not be checked ({ex.GetType().Name}).");
        }
    }

    private sealed class PublicationTarget(ImportDatasetInputs inputs, IServiceProvider services)
    {
        public string ServiceName { get; } = string.IsNullOrWhiteSpace(inputs.ServiceName) ? "default" : inputs.ServiceName.Trim();

        public string OperationalSchema { get; } = string.IsNullOrWhiteSpace(inputs.TargetSchema)
            ? ResolveOperationalSchema(services)
            : inputs.TargetSchema.Trim();

        public Guid? ConnectionId { get; } = Guid.TryParse(inputs.ConnectionRef, out var connectionId) ? connectionId : null;

        public LayerPublishRequest RequestBeforeImport() => RequestFor(OperationalSchema, ImportedTableNames.Current(inputs.TableName));

        public LayerPublishRequest RequestFor(string schema, string table, ImportResult? imported = null) => new()
        {
            Schema = schema,
            Table = table,
            LayerName = inputs.LayerName,
            Description = inputs.Description,
            GeometryColumn = ImportTableGeometryColumn,
            PrimaryKey = ImportTablePrimaryKey,
            Fields = imported is null ? [] : BuildPublishedImportFields(imported.TypedColumns),
            Srid = imported?.StoredSrid ?? inputs.TargetSrid,
            StorageCrsCoordinateEpoch = imported?.StorageCrsCoordinateEpoch,
            ServiceName = ServiceName,
            ConnectionId = ConnectionId,
            RefreshesPublishedLayer = true,
            Enabled = true
        };
    }

    private sealed class PublicationAdmission(ILayerPublishingService publishingService, PublicationTarget target)
    {
        // The importer reports a failed commit participant without its reason, so the reason is kept here.
        public LayerPublishingException? ReplacementRefusal { get; private set; }

        public Task RequireBeforeImportAsync(string connectionString, CancellationToken cancellationToken)
            => publishingService.RequireImportCanBePublishedAsync(connectionString, target.RequestBeforeImport(), cancellationToken);

        public async ValueTask RequireReplacementAsync(ImportCommitScope scope, CancellationToken cancellationToken)
        {
            if (!scope.ReplacesExistingTable)
            {
                return;
            }

            try
            {
                await publishingService.RequireImportedTableCanBePublishedAsync(
                    scope, target.RequestFor(scope.Schema, scope.PhysicalTable), cancellationToken).ConfigureAwait(false);
            }
            catch (LayerPublishingException ex)
            {
                ReplacementRefusal = ex;
                throw;
            }
        }
    }
}
