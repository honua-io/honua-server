// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    public async Task RequireImportCanBePublishedAsync(
        string connectionString, LayerPublishRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        await AdmitPublicationAsync(request, cancellationToken).ConfigureAwait(false);
        await using var databases = await OpenPublicationDatabasesAsync(connectionString, request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        if (!databases.SourceIsCatalog)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Imported tables are stored in the server's own database, but this connection reaches another database. "
                + "Use a connection to the server's database.");
        }
    }

    private sealed record AdmittedPublication(string Schema, string Table, string ServiceName, PublicationScope Scope);

    // The refusals that need only the request and the current catalog, not the source table.
    private async Task<AdmittedPublication> AdmitPublicationAsync(LayerPublishRequest request, CancellationToken cancellationToken)
    {
        var schema = request.Schema?.Trim();
        var table = request.Table?.Trim();
        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema and table are required.");
        }

        if (string.IsNullOrWhiteSpace(request.LayerName))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Layer name is required.");
        }

        if (request.ServiceLayerIndex is < 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "serviceLayerIndex must be zero or greater.");
        }

        if (!LayerPublishSourceMetadataBounds.TryValidate(request, out var sourceMetadataError))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, sourceMetadataError!);
        }

        if (!IsSafeIdentifier(schema) || !IsSafeIdentifier(table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema or table contains invalid characters.");
        }

        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                CommittedSinkSchemaGate.RefusalMessage(_schemaConfiguration, schema, table));
        }

        var serviceName = NormalizeServiceName(request.ServiceName);
        var publicationScope = ResolvePublicationScope(request.Namespace, _tenantContext?.TenantId);
        var (scopeGraph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        ValidatePublicationScope(scopeGraph, serviceName, publicationScope);
        PublishedServiceOrganization.RequirePublicNameForNewService(scopeGraph, serviceName, request);
        return new(schema, table, serviceName, publicationScope);
    }
}
