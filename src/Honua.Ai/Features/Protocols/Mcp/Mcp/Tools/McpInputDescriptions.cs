// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Ai.Protocols.Mcp.Tools;

internal static class McpInputDescriptions
{
    private static readonly Dictionary<string, string> IdentityLists = new(StringComparer.Ordinal)
    {
        ["api-key"] = "honua_admin_api_key_list",
        ["role"] = "honua_admin_role_list",
        ["user"] = "honua_admin_user_list",
        ["oidc-provider"] = "honua_admin_oidc_provider_list",
        ["oauth-client"] = "honua_admin_oauth_client_list",
        ["field-mask-policy"] = "honua_admin_field_mask_policy_list",
        ["rls-policy"] = "honua_admin_rls_policy_list",
        ["rate-limit-policy"] = "honua_admin_rate_limit_policy_list",
    };

    private static readonly HashSet<(string Operation, string Parameter)> CallerInputs =
    [
        ("admin.connections.create", "name"), ("admin.connections.create", "host"),
        ("admin.connections.create", "databaseName"), ("admin.connections.create", "username"),
        ("admin.import.upload-object", "sourceUri"), ("admin.import.upload-object", "tableName"),
        ("admin.import.upload-url", "sourceUrl"), ("admin.import.upload-url", "tableName"),
        ("admin.import.preview", "fileName"), ("admin.import.preview-url", "sourceUrl"),
        ("admin.layer.publish", "layerName"), ("admin.layer.set-enabled", "enabled"),
        ("admin.layer.drawing-info.set", "body"), ("admin.layer.popup-info.set", "body"),
        ("admin.layer.style.import-sld", "body"), ("admin.oauth-scope.define", "scope"),
        ("admin.rate-limit-policy.create", "key"), ("admin.rate-limit-policy.create", "name"),
        ("admin.rate-limit-policy.create", "scope"), ("admin.rate-limit-policy.create", "requestsPerWindow"),
        ("admin.rate-limit-policy.create", "windowDurationSeconds"), ("admin.rate-limit-policy.status", "key"),
        ("admin.rls-policy.create", "claimType"), ("admin.role.create", "name"),
        ("admin.role.permissions.set", "permissions"), ("admin.services.protocols.set", "enabledProtocols"),
        ("admin.tenant.create", "tenantId"), ("folder.create", "name"),
        ("dataset.stage.preview", "intentId"), ("dataset.stage.preview", "schema"),
        ("dataset.stage.preview", "targetSrid"), ("dataset.stage.preview", "sourceSrid"),
        ("dataset.stage.import", "intentId"), ("dataset.stage.import", "schema"),
        ("dataset.stage.import", "targetSrid"), ("dataset.stage.import", "sourceSrid"),
        ("dataset.stage.discard", "intentId"),
    ];

    internal static string Describe(string operationId, string parameter, string description)
    {
        if (operationId == "admin.import.preview" && parameter == "file")
            return "Caller-supplied base64-encoded file content. Supply fileName with its original format extension.";
        if (operationId.StartsWith("dataset.stage.", StringComparison.Ordinal) && parameter == "targetId")
            return $"Caller-supplied replay label. {description} Reuse the same value when replaying this import.";
        var source = ReadSource(operationId, parameter);
        if (source is not null) return $"{description} Source: {source}.";
        if (operationId is "admin.layer.display.set" or "admin.layer.spatial.set" or
            "admin.layer.extrusion.set" or "admin.layer.status.set")
        {
            var readTool = PublishedOperationTool.ProjectName(operationId[..^3] + "get");
            return $"Caller-supplied patch value. {description} Read current values with {readTool}; omitted fields are preserved.";
        }
        return CallerInputs.Contains((operationId, parameter)) ? $"Caller-supplied. {description}" : description;
    }

    private static string? ReadSource(string operationId, string parameter)
    {
        if (parameter == "id") return IdentitySource(operationId);
        if (operationId.StartsWith("dataset.stage.", StringComparison.Ordinal))
        {
            return parameter switch
            {
                "jobId" or "resultPackageId" or "artifactId" or "referenceSha256"
                    => "honua_get_job_results (server artifact reference)",
                "previewFingerprint" => PublishedOperationTool.ProjectName("dataset.stage.preview"),
                _ => null,
            };
        }
        return parameter switch
        {
            "connectionId" => "honua_admin_connections_list",
            "serviceName" or "service" => PublishedOperationTool.ProjectName("admin.services.list"),
            "storageLayerId" => "honua_admin_connection_layers_list (storage layerId)",
            "serviceLayerIndex" => "honua_list_layers (serviceLayerIndex)",
            "layerId" => "honua_list_layers (serviceLayerIndex)",
            "layer" => "honua_list_layers (or caller-selected policy wildcard)",
            "role" or "roles" => "honua_admin_role_list",
            "attribute" => "honua_describe_layer (field name)",
            "tenantId" when operationId != "admin.tenant.create" => "honua_admin_tenant_list",
            "scope" when operationId == "admin.oauth-scope.delete" => "honua_admin_oauth_scope_list",
            "schema" or "table" when operationId is "admin.layer.publish" or "admin.connections.tables.validate"
                or "admin.connections.tables.delete"
                => "honua_admin_connection_tables_list",
            "folderId" or "If-Match" => PublishedOperationTool.ProjectName("folder.list"),
            "etag" when operationId is "admin.metadata.layer-discovery.set" or "admin.metadata.service-discovery.set"
                => $"{PublishedOperationTool.ProjectName(operationId[..^3] + "get")} (etag)",
            "expectedRevisionId" when operationId is "admin.oidc-provider.undo" or "admin.rate-limit-policy.undo"
                => $"{PublishedOperationTool.ProjectName(operationId[..^4] + "revisions")} (revisionId)",
            "exportId" when operationId is "admin.exports.get" or "admin.exports.delete"
                => PublishedOperationTool.ProjectName("admin.exports.list"),
            "source" when operationId == "admin.exports.create"
                => "honua_list_layers (serviceId, and serviceLayerIndex as layerId)",
            _ => null
        };
    }

    private static string? IdentitySource(string operationId)
    {
        if (operationId.StartsWith("folder.", StringComparison.Ordinal)) return PublishedOperationTool.ProjectName("folder.list");
        if (operationId.StartsWith("admin.connections.", StringComparison.Ordinal)) return "honua_admin_connections_list";
        var parts = operationId.Split('.');
        return parts.Length > 2 && IdentityLists.TryGetValue(parts[1], out var source) ? source : null;
    }
}
