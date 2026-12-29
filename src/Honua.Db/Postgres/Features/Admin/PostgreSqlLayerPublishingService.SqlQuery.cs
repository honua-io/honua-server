// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private async Task<PublishedLayerSummary> PublishSqlQueryLayerAsync(
        string connectionString,
        LayerPublishRequest request,
        CancellationToken cancellationToken)
    {
        ValidateSqlQueryPublishPreconditions(request);
        var (serviceName, publicationScope) = await AdmitSqlQueryPublicationAsync(request, cancellationToken)
            .ConfigureAwait(false);
        var capabilities = ResolveSqlQueryCapabilities(request.Capabilities);

        var publishConnectionString = (sessionLockConnections?.Value ?? PostgresSessionLockConnections.Pooled)
            .Resolve(connectionString);
        await using var connection = new NpgsqlConnection(publishConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var databases = await AttachCatalogAsync(connection, request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);

        var introspection = await PostgreSqlSqlQueryIntrospectionService.IntrospectAsync(
            connection,
            new SqlQueryIntrospectionRequest(request.SqlQuery!, request.PrimaryKey, request.GeometryColumn),
            cancellationToken).ConfigureAwait(false);

        var plan = await BuildSqlQueryCatalogPlanAsync(
            databases,
            (request, serviceName, publicationScope, capabilities, introspection),
            cancellationToken).ConfigureAwait(false);
        return await CommitPublicationCatalogAsync(databases, plan, cancellationToken).ConfigureAwait(false);
    }

    private void ValidateSqlQueryPublishPreconditions(LayerPublishRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.LayerName))
        {
            throw InvalidPublication("Layer name is required.");
        }

        if (request.ServiceLayerIndex is < 0)
        {
            throw InvalidPublication("serviceLayerIndex must be zero or greater.");
        }

        if (request.CreateEditableCopy || request.StorageMode == LayerStorageMode.Managed)
        {
            throw InvalidPublication("Parameterized SQL query layers are read-only and cannot be published as managed or editable copies.");
        }

        if (!LayerPublishSourceMetadataBounds.TryValidate(request, out var sourceMetadataError))
        {
            throw InvalidPublication(sourceMetadataError!);
        }

        if (_tenantContext is { TenantId.Length: > 0 } && !request.PlatformAdminAuthorizedForSqlQuery)
        {
            throw new UnauthorizedAccessException(
                "Publishing a parameterized SQL query layer under multi-tenancy requires platform administrator authority.");
        }
    }

    private async Task<(string ServiceName, PublicationScope Scope)> AdmitSqlQueryPublicationAsync(
        LayerPublishRequest request,
        CancellationToken cancellationToken)
    {
        var serviceName = NormalizeServiceName(request.ServiceName);
        var publicationScope = ResolvePublicationScope(request.Namespace, _tenantContext?.TenantId);
        var (scopeGraph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        ValidatePublicationScope(scopeGraph, serviceName, publicationScope);
        PublishedServiceOrganization.RequireNewService(scopeGraph, serviceName, request);
        PublishedServiceOrganization.RequirePublicNameForNewService(scopeGraph, serviceName, request);
        return (serviceName, publicationScope);
    }

    private static IReadOnlyList<string> ResolveSqlQueryCapabilities(IReadOnlyList<string>? requestedCapabilities)
    {
        var capabilities = ResolvePublicationCapabilities(requestedCapabilities, managedStore: false);
        var hasEditCapability = capabilities.Any(static capability =>
            capability.Equals(MetadataV2EditCapabilities.Create, StringComparison.OrdinalIgnoreCase) ||
            capability.Equals(MetadataV2EditCapabilities.Update, StringComparison.OrdinalIgnoreCase) ||
            capability.Equals(MetadataV2EditCapabilities.Delete, StringComparison.OrdinalIgnoreCase) ||
            capability.Equals(MetadataV2EditCapabilities.Editing, StringComparison.OrdinalIgnoreCase));
        if (hasEditCapability)
        {
            throw InvalidPublication("Parameterized SQL query layers are read-only and cannot be edited.");
        }

        return capabilities;
    }

    private async Task<PublicationCatalogPlan> BuildSqlQueryCatalogPlanAsync(
        PublicationDatabases databases,
        (LayerPublishRequest Request, string ServiceName, PublicationScope Scope, IReadOnlyList<string> Capabilities, SqlQueryIntrospectionResult Introspection) input,
        CancellationToken cancellationToken)
    {
        var (request, serviceName, publicationScope, capabilities, introspection) = input;
        var geometryColumn = introspection.GeometryColumn?.Name;
        var serviceSrid = await ResolveExistingServiceSridAsync(databases.Catalog, serviceName, cancellationToken)
            .ConfigureAwait(false);
        var sourceSrid = ResolveSqlQuerySourceSrid(introspection, request);
        var srid = PublishedSrid(serviceSrid, request, sourceSrid);
        var storageSrid = sourceSrid ?? srid;
        var (fields, primaryKeyName, fieldWarnings) = BuildSqlQueryFields(request, introspection, geometryColumn);
        var layerId = await ReserveLayerIdAsync(databases.Catalog, transaction: null, cancellationToken)
            .ConfigureAwait(false);
        var logicalSchema = string.IsNullOrWhiteSpace(request.Schema) ? "sql_query" : request.Schema.Trim();
        var logicalTable = string.IsNullOrWhiteSpace(request.Table) ? request.LayerName.Trim() : request.Table.Trim();
        var storage = PublishedLayerStorage.ForSqlQuery(new SqlQueryStorageSpec
        {
            Schema = logicalSchema,
            Table = logicalTable,
            PrimaryKeyColumn = primaryKeyName,
            GeometryColumn = geometryColumn,
            StorageSrid = storageSrid,
            SqlQuery = request.SqlQuery!
        });

        return CreateSqlQueryCatalogPlan(
            (request, serviceName, databases.ForeignConnectionId, publicationScope, capabilities),
            (layerId, srid, geometryColumn, primaryKeyName, storage, fields, fieldWarnings));
    }

    private static int? ResolveSqlQuerySourceSrid(SqlQueryIntrospectionResult introspection, LayerPublishRequest request)
    {
        if (introspection.GeometryColumn is null)
        {
            return null;
        }

        var sourceSrid = introspection.GeometrySrid is > 0
            ? introspection.GeometrySrid
            : request.Srid is > 0 ? request.Srid : null;
        if (sourceSrid is null)
        {
            throw InvalidPublication(
                "Unable to determine the SRID of the SQL query geometry column. Provide 'srid' or return geometries with a non-zero SRID.");
        }

        return sourceSrid;
    }

    private static PublicationCatalogPlan CreateSqlQueryCatalogPlan(
        (LayerPublishRequest Request, string ServiceName, Guid? ForeignConnectionId, PublicationScope Scope, IReadOnlyList<string> Capabilities) context,
        (int LayerId, int Srid, string? GeometryColumn, string PrimaryKeyName, PublishedLayerStorage Storage, List<LayerFieldInsert> Fields, IReadOnlyList<string>? Warnings) details)
        => new()
        {
            Request = context.Request,
            ServiceName = context.ServiceName,
            SourceConnectionId = context.ForeignConnectionId,
            SourceSchema = details.Storage.Schema,
            PublishedTable = details.Storage.Table,
            LayerId = details.LayerId,
            Storage = details.Storage,
            Extent = null,
            GeometryType = ResolveSqlQueryGeometryType(context.Request, details.GeometryColumn),
            Srid = details.Srid,
            Fields = details.Fields,
            ManagedCopySchema = null,
            ResourcePrimaryKeyColumn = details.PrimaryKeyName,
            ResourceGeometryColumn = details.GeometryColumn,
            StorageCoordinateEpoch = context.Request.StorageCrsCoordinateEpoch,
            Capabilities = context.Capabilities,
            Scope = context.Scope,
            FieldNameWarnings = details.Warnings,
            InvalidGeometryCheck = null,
            RequireSourceSchemaUnchanged = static _ => Task.CompletedTask,
            RequireSourceTableUnpublished = static _ => Task.CompletedTask
        };

    private static (List<LayerFieldInsert> Fields, string PrimaryKeyName, IReadOnlyList<string>? Warnings) BuildSqlQueryFields(
        LayerPublishRequest request,
        SqlQueryIntrospectionResult introspection,
        string? geometryColumn)
    {
        var selectedColumns = ResolveSelectedColumns(introspection.Columns, request.Fields);
        if (selectedColumns.Count == 0)
        {
            throw InvalidPublication("No fields selected for publishing.");
        }

        var primaryKeyColumn = selectedColumns.FirstOrDefault(col =>
            string.Equals(col.Name, introspection.PrimaryKeyColumn.Name, StringComparison.OrdinalIgnoreCase))
            ?? throw InvalidPublication(
                $"Primary key field '{introspection.PrimaryKeyColumn.Name}' must be included in selected fields.");

        var geometryField = string.IsNullOrWhiteSpace(geometryColumn)
            ? (PublishedGeometryField?)null
            : new PublishedGeometryField(
                geometryColumn,
                introspection.IsGeography ? MetadataV2FieldType.Geography : MetadataV2FieldType.Geometry);
        var attributeColumns = string.IsNullOrWhiteSpace(geometryColumn)
            ? selectedColumns
            : selectedColumns
                .Where(col => !string.Equals(col.Name, geometryColumn, StringComparison.OrdinalIgnoreCase))
                .ToList();
        var fields = WithExactFieldTypes(
            BuildLayerFields(attributeColumns, primaryKeyColumn, geometryField, request.FieldDomains),
            attributeColumns,
            PublishFieldTypePolicy.ForPublish(request, primaryKeyColumn.Name));
        var publishedNames = WithPublishableFieldNames(
            fields, primaryKeyColumn.Name, ReservedNamesFor(request, primaryKeyColumn.Name));
        _ = ResolveTemporalColumnForPublish(request.TemporalColumn, publishedNames.Fields);
        return (publishedNames.Fields, primaryKeyColumn.Name, publishedNames.Warnings);
    }

    private static string ResolveSqlQueryGeometryType(LayerPublishRequest request, string? geometryColumn)
    {
        if (string.IsNullOrWhiteSpace(geometryColumn))
        {
            if (!string.IsNullOrWhiteSpace(request.GeometryType) || request.HasZ || request.HasM)
            {
                throw InvalidPublication("An attribute-only SQL query layer cannot declare geometry type or dimensions.");
            }

            return "None";
        }

        return string.IsNullOrWhiteSpace(request.GeometryType)
            ? "Geometry"
            : NormalizeGeometryType(request.GeometryType);
    }
}
