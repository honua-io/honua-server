// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static class LayerPublishRequestMapper
{
    internal static bool TryParseStorageMode(string? value, out LayerStorageMode storageMode)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Equals("source", StringComparison.OrdinalIgnoreCase))
        {
            storageMode = LayerStorageMode.Source;
            return true;
        }

        if (normalized.Equals("managed", StringComparison.OrdinalIgnoreCase))
        {
            storageMode = LayerStorageMode.Managed;
            return true;
        }

        storageMode = LayerStorageMode.Source;
        return false;
    }

    private enum SqlQueryPublishPrivilege
    {
        Standard,
        PlatformAdmin,
    }

    private readonly record struct PublishDomainTarget(
        Guid ConnectionId,
        string? TenantId,
        SqlQueryPublishPrivilege SqlQueryPrivilege);

    internal static LayerPublishRequest CreateDomain(
        PublishLayerRequest request,
        Guid connectionId,
        string? tenantId)
        => BuildDomain(request, new PublishDomainTarget(connectionId, tenantId, SqlQueryPublishPrivilege.Standard));

    internal static LayerPublishRequest CreatePlatformAdminDomain(
        PublishLayerRequest request,
        Guid connectionId,
        string? tenantId)
        => BuildDomain(request, new PublishDomainTarget(connectionId, tenantId, SqlQueryPublishPrivilege.PlatformAdmin));

    private static LayerPublishRequest BuildDomain(PublishLayerRequest request, PublishDomainTarget target)
    {
        var (sourceGovernance, storageMode) = ValidateAndResolveRequest(request, target.TenantId);
        return new LayerPublishRequest
        {
            CreateEditableCopy = request.CreateEditableCopy,
            Schema = request.Schema ?? string.Empty,
            Table = request.Table ?? string.Empty,
            LayerName = request.LayerName,
            Description = request.Description,
            GeometryColumn = request.GeometryColumn,
            GeometryType = request.GeometryType,
            HasZ = request.HasZ,
            HasM = request.HasM,
            Srid = request.Srid,
            PrimaryKey = request.PrimaryKey,
            GlobalIdField = request.GlobalIdField,
            TemporalColumn = request.TemporalColumn,
            SupportsAttachments = request.SupportsAttachments,
            ExactTypes = request.ExactTypes,
            Fields = request.Fields ?? Array.Empty<string>(),
            FieldDomains = CloneFieldDomains(request.FieldDomains),
            Subtypes = request.Subtypes,
            AttributeRules = request.AttributeRules,
            ServiceName = request.ServiceName,
            RequireNewService = request.RequireNewService,
            ServiceLayerIndex = request.ServiceLayerIndex,
            FolderId = request.FolderId,
            PublicName = request.PublicName,
            Namespace = request.Namespace,
            ConnectionId = target.ConnectionId == Guid.Empty ? null : target.ConnectionId,
            Enabled = request.Enabled,
            SourceGovernance = sourceGovernance,
            StorageMode = storageMode,
            SqlQuery = request.SqlQuery,
            PlatformAdminAuthorizedForSqlQuery = target.SqlQueryPrivilege == SqlQueryPublishPrivilege.PlatformAdmin,
            Capabilities = request.Capabilities
        };
    }

    private static Dictionary<string, MetadataV2FieldDomain> CloneFieldDomains(
        IReadOnlyDictionary<string, MetadataV2FieldDomain>? fieldDomains) => fieldDomains is not null
        ? new Dictionary<string, MetadataV2FieldDomain>(fieldDomains, StringComparer.OrdinalIgnoreCase)
        : new Dictionary<string, MetadataV2FieldDomain>(StringComparer.OrdinalIgnoreCase);

    private static (LayerSourceGovernance? Governance, LayerStorageMode StorageMode) ValidateAndResolveRequest(
        PublishLayerRequest request,
        string? tenantId)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateSourceTargetAndNamespace(request, tenantId);
        if (!LayerSourceGovernance.TryCreate(
                request.License, request.Attribution, request.Publisher, request.LicenseUrl, request.SourceUrl,
                out var sourceGovernance, out var governanceError))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, $"Validation failed: {governanceError}");
        }

        if (request.ServiceLayerIndex is < 0)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, "Validation failed: serviceLayerIndex must be zero or greater.");
        }

        if (!TryParseStorageMode(request.StorageMode, out var storageMode))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, "Validation failed: storageMode must be 'source' or 'managed'.");
        }

        if (!LayerPublishSourceMetadataBounds.TryValidate(request.FieldDomains, request.Subtypes, request.AttributeRules, out var sourceMetadataError))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, $"Validation failed: {sourceMetadataError}");
        }

        return (sourceGovernance, storageMode);
    }

    private static void ValidateSourceTargetAndNamespace(PublishLayerRequest request, string? tenantId)
    {
        if (request.SqlQuery is null && string.IsNullOrWhiteSpace(request.Schema))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, "Validation failed: The Schema field is required.");
        }

        if (request.SqlQuery is null && string.IsNullOrWhiteSpace(request.Table))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, "Validation failed: The Table field is required.");
        }

        if (!LayerPublicationNamespace.IsValid(request.Namespace))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Validation failed: namespace must contain 1-128 ASCII letters, digits, '.', '_' or '-'.");
        }

        if (request.Namespace is not null && string.IsNullOrWhiteSpace(tenantId))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Validation failed: namespaced publication requires a resolved tenant.");
        }
    }

    internal static PublishLayerRequest ToHttp(LayerPublishRequest request) => new()
    {
        CreateEditableCopy = (request ?? throw new ArgumentNullException(nameof(request))).CreateEditableCopy,
        Schema = request.Schema,
        Table = request.Table,
        LayerName = request.LayerName,
        Description = request.Description,
        License = request.SourceGovernance?.License,
        Attribution = request.SourceGovernance?.Attribution,
        Publisher = request.SourceGovernance?.Publisher,
        LicenseUrl = request.SourceGovernance?.LicenseUrl,
        SourceUrl = request.SourceGovernance?.SourceUrl,
        GeometryColumn = request.GeometryColumn,
        GeometryType = request.GeometryType,
        HasZ = request.HasZ,
        HasM = request.HasM,
        Srid = request.Srid,
        PrimaryKey = request.PrimaryKey,
        GlobalIdField = request.GlobalIdField,
        TemporalColumn = request.TemporalColumn,
        SupportsAttachments = request.SupportsAttachments,
        ExactTypes = request.ExactTypes,
        Fields = request.Fields ?? Array.Empty<string>(),
        FieldDomains = request.FieldDomains,
        Subtypes = request.Subtypes,
        AttributeRules = request.AttributeRules,
        ServiceName = request.ServiceName,
        RequireNewService = request.RequireNewService,
        ServiceLayerIndex = request.ServiceLayerIndex,
        FolderId = request.FolderId,
        PublicName = request.PublicName,
        Namespace = request.Namespace,
        Enabled = request.Enabled,
        StorageMode = request.StorageMode == LayerStorageMode.Managed ? "managed" : "source",
        SqlQuery = request.SqlQuery,
        Capabilities = request.Capabilities
    };
}
