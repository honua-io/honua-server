// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

// The refusals a publication would meet, raised while the import can still leave the table as it was.
internal sealed partial class GeoservicesLayerPublicationService
{
    internal sealed record IntendedLayer(GeoservicesImportRequest Request, string Schema, GeoservicesLayerInfo Source)
    {
        public bool SupportsAttachments { get; init; }
    }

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

    public Task RequireReplacedRowsCanBePublishedAsync(NpgsqlTransaction transaction, IntendedLayer layer, CancellationToken cancellationToken)
        => RefuseUnpublishableAsync(layer, publishRequest =>
            _layerPublishingService!.RequireImportedTableCanBePublishedAsync(
                new ImportCommitScope
                {
                    Transaction = transaction,
                    Schema = layer.Schema,
                    PhysicalTable = layer.Request.TableName,
                    FeatureCount = 0,
                    ReplacesExistingTable = true
                },
                publishRequest,
                cancellationToken));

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
