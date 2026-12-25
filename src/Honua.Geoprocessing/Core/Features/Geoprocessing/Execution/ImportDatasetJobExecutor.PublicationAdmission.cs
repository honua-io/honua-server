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
    private const string PublishFailedAfterImport =
        $"{HandledProcessId} imported the new rows, but publishing them failed. The table already holds the new rows";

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

        public IReadOnlyList<LayerPublishRequest> RequestsBeforeImport()
            => [.. ImportedTableNames.Candidates(inputs.TableName).Select(table => RequestFor(OperationalSchema, table))];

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
        // The import result cannot tell this refusal from its own, so the reason is kept here.
        public LayerPublishingException? ReplacementRefusal { get; private set; }

        public async Task RequireBeforeImportAsync(string connectionString, CancellationToken cancellationToken)
            => await publishingService.RequireImportCanBePublishedAsync(
                connectionString, await RequestForTargetTableAsync(connectionString, cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);

        // A dataset imported before long names were hashed keeps its table, and its layer, under the earlier name.
        private async Task<LayerPublishRequest> RequestForTargetTableAsync(string connectionString, CancellationToken cancellationToken)
        {
            var requests = target.RequestsBeforeImport();
            foreach (var earlier in requests.Skip(1))
            {
                if (await publishingService.FindPublishedSourceLayerAsync(connectionString, earlier, cancellationToken).ConfigureAwait(false)
                    is not null)
                {
                    return earlier;
                }
            }

            return requests[0];
        }

        public async ValueTask RequireReplacementAsync(ImportCommitScope scope, CancellationToken cancellationToken)
        {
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
