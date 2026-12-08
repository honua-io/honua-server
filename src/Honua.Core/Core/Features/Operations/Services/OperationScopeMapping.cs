// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Core.Features.Operations.Services;

// An unknown operation identity has no scope mapping, so an approval cannot invent scope authority.
public static class OperationScopeMapping
{
    public static bool TryResolve(OperationRequest request, out OperatorOperation operation)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (FolderOperation(request.OperationId) is { } folderOperation)
        {
            operation = folderOperation;
            return true;
        }

        if (TryResolveAdminAccessOperation(request.OperationId, out operation))
            return true;

        if (request.GatewayRequest is { } gateway)
        {
            operation = gateway.Kind switch
            {
                OperationClass.Deploy when string.Equals(
                    gateway.ActionDiscriminator, "deploy.rollback", StringComparison.Ordinal) => OperatorOperation.Rollback,
                OperationClass.Deploy => OperatorOperation.Publish,
                OperationClass.MetadataRelease => OperatorOperation.Publish,
                OperationClass.Seed => OperatorOperation.Create,
                OperationClass.Geoprocess => OperatorOperation.ExecuteMutatingProcess,
                OperationClass.ServicePublish => OperatorOperation.Publish,
                OperationClass.StudioDraftMutation => ResolveStudioOperation(request.OperationId),
                _ => default,
            };

            return gateway.Kind != OperationClass.AdminConfigChange
                && (gateway.Kind != OperationClass.StudioDraftMutation || IsStudioOperation(request.OperationId));
        }

        operation = request.OperationId switch
        {
            "service.publish" or "style.apply-preset" => OperatorOperation.Publish,
            "control-plane.deploy.rollback" or "control-plane.coordinated-release.rollback" => OperatorOperation.Rollback,
            "studio.draft.create" or "studio.draft.update" or "studio.draft.restore-revision" or "studio.draft.save-version" or
                "studio.draft.delete" or "studio.draft.validate" or "studio.draft.preview-plan" or
                "studio.content.reopen-version" or "studio.content.create-publication-request" or
                "studio.content.rollback" => ResolveStudioOperation(request.OperationId),
            "admin.ai.admission.initialize" or "admin.ai.admission.policy-update" or
                "admin.ai.admission.stop" or "admin.ai.admission.resume" => OperatorOperation.Update,
            "admin.layer.publish" => OperatorOperation.Publish,
            "admin.connections.list" or "admin.connections.tables.discover" or
                "admin.connections.layers.list" or "admin.connections.objects.list" or
                "admin.exports.list" or "admin.exports.get" => OperatorOperation.Read,
            "admin.connections.create" or "admin.exports.create" or "admin.import.upload" or "admin.import.upload-url" or
                "admin.import.upload-object" or "dataset.stage.import" => OperatorOperation.Create,
            // Every tool whose call can be approved changes data. Before it replays, each operation the tool
            // runs is also held to the proposer's own scope for it.
            "agent.tool-call" => OperatorOperation.Create,
            "admin.connections.delete" or "admin.connections.tables.delete" or "admin.exports.delete" or
                "admin.import.jobs.cancel" => OperatorOperation.Delete,
            "admin.layer.set-enabled" or "admin.layer.fields.set" or "admin.layer.filter.set" or
                "admin.layer.popup-info.set" or "admin.layer.drawing-info.set" or
                "admin.layer.style.set" or "admin.layer.style.import-sld" or
                "admin.services.protocols.set" or "admin.services.access-policy.set" or
                "admin.services.timeinfo.set" or "admin.services.layer-metadata.set" or
                "admin.metadata.layer-discovery.set" or "admin.metadata.service-discovery.set" or
                "admin.connections.update" or "admin.connections.extents.refresh" or
                "admin.connections.features.refresh" => OperatorOperation.Update,
            _ => ResolveUnlistedOperation(request.OperationId),
        };
        return operation != default;
    }

    // Layer configuration landed with the display/spatial tools. Dataset inspection is the
    // read-only Publish slice (formats, limits, file/URL previews and table validation).
    private static OperatorOperation ResolveUnlistedOperation(string operationId)
    {
        var layer = ResolveLayerConfiguration(operationId);
        if (layer != default)
        {
            return layer;
        }

        var dataset = ResolveDatasetInspection(operationId);
        return dataset != default ? dataset : ResolveAdminOperateOperation(operationId);
    }

    private static OperatorOperation ResolveLayerConfiguration(string operationId) => operationId switch
    {
        "admin.layer.display.get" or "admin.layer.spatial.get" or "admin.layer.fields.get" or
            "admin.layer.filter.get" or "admin.layer.popup-info.get" or "admin.layer.drawing-info.get" or
            "admin.layer.style.get" or "admin.layer.style.export-sld" or
            "admin.services.list" or "admin.services.settings.get" => OperatorOperation.Read,
        "admin.layer.display.set" or "admin.layer.spatial.set" => OperatorOperation.Update,
        _ => default,
    };

    private static OperatorOperation ResolveDatasetInspection(string operationId) => operationId switch
    {
        "admin.import.formats" or "admin.import.limits" or "admin.import.preview" or
            "admin.import.preview-url" or "admin.connections.tables.validate" or
            "admin.connections.get" or "admin.connections.test-draft" or "admin.connections.test" or
            "admin.import.jobs.list" or "admin.import.jobs.get" or
            "admin.import.uploads.progress" => OperatorOperation.Read,
        _ => default,
    };

    private static OperatorOperation ResolveAdminOperateOperation(string operationId) => operationId switch
    {
        "admin.metadata.release-packages.list" or "admin.metadata.release-packages.get" or
            "admin.metadata.release-packages.gitops-manifest" or "admin.metadata.releases.status" or
            "admin.cache.status" or "admin.license.status" or "admin.license.entitlements" or
            "admin.configuration.summary" or "admin.configuration.secrets.validate" or
            "admin.server.capabilities" or "admin.server.features" => OperatorOperation.Read,
        "admin.metadata.release-packages.create" or "admin.metadata.prevalidate" => OperatorOperation.Create,
        "admin.metadata.releases.activate" => OperatorOperation.Publish,
        "admin.metadata.coordinated-releases.rollback" => OperatorOperation.Rollback,
        "admin.cache.invalidate" => OperatorOperation.Delete,
        "admin.license.upload" => OperatorOperation.Update,
        _ => default,
    };

    // For a scope-governed caller, a missing catalog mapping is refused, because a missing entry cannot grant OAuth authority.
    public static bool ExceedsScopeAuthority(OperationRequest request, OperationPolicyContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return context.ScopeGoverned
            && (!TryResolve(request, out var requiredOperation) || ExceedsScopeAuthority(requiredOperation, context));
    }

    // A scope-governed caller's recorded scopes must all be recognized and must permit the operation.
    public static bool ExceedsScopeAuthority(OperatorOperation requiredOperation, OperationPolicyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ScopeGoverned
            && (context.RecognizedScopes.Count == 0
                || context.RecognizedScopes.Any(scope =>
                    !OperatorScopeCatalog.SupportedScopes.Contains(scope, StringComparer.Ordinal))
                || !OperatorScopeCatalog.PermitsOperation(
                    context.RecognizedScopes.ToHashSet(StringComparer.Ordinal), requiredOperation));
    }

    private static OperatorOperation? FolderOperation(string operationId) => operationId switch
    {
        "folder.list" => OperatorOperation.Read,
        "folder.create" or "folder.update" or "folder.delete" or "service.move" => OperatorOperation.Publish,
        _ => null
    };

    private static bool IsStudioOperation(string operationId)
        => ResolveStudioOperation(operationId) != default;

    // Every Studio mutation routed through the canonical runtime needs a mapping: the dispatcher
    // refuses any scope-governed submission it cannot map, so an unmapped identity made
    // OAuth reopen, publication proposals, rollback and validation fail before an envelope existed.
    // The operations mirror StudioAuthorizationService's scope ceiling.
    private static OperatorOperation ResolveStudioOperation(string operationId)
        => operationId switch
        {
            "studio.draft.create" or "studio.content.reopen-version" => OperatorOperation.Create,
            "studio.draft.update" or "studio.draft.restore-revision" or "studio.draft.save-version" => OperatorOperation.Update,
            "studio.draft.delete" => OperatorOperation.Delete,
            "studio.draft.validate" or "studio.draft.preview-plan" => OperatorOperation.Read,
            "studio.content.create-publication-request" => OperatorOperation.Publish,
            "studio.content.rollback" => OperatorOperation.Rollback,
            _ => default,
        };

    private static bool TryResolveAdminAccessOperation(string operationId, out OperatorOperation operation)
    {
        var isAccessFamily = operationId.StartsWith("admin.api-key.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.role.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.user.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.tenant.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.oidc-provider.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.oauth-client.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.oauth-scope.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.rate-limit-policy.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.field-mask-policy.", StringComparison.Ordinal) ||
            operationId.StartsWith("admin.rls-policy.", StringComparison.Ordinal);
        if (!isAccessFamily)
        {
            operation = default;
            return false;
        }

        // Access-family reads expose key, user, tenant and provider inventories, so a
        // scope-governed bearer needs read authority for them and not merely discover/create.
        if (operationId is "admin.oidc-provider.revisions" or "admin.rate-limit-policy.revisions" ||
            operationId.EndsWith(".list", StringComparison.Ordinal) ||
            operationId.EndsWith(".get", StringComparison.Ordinal) ||
            operationId.EndsWith(".status", StringComparison.Ordinal) ||
            operationId.EndsWith(".test", StringComparison.Ordinal) ||
            operationId.EndsWith(".export", StringComparison.Ordinal) ||
            operationId.EndsWith(".effective-permissions", StringComparison.Ordinal) ||
            operationId.EndsWith(".permissions.get", StringComparison.Ordinal))
        {
            operation = OperatorOperation.Read;
            return true;
        }

        operation = operationId.EndsWith(".create", StringComparison.Ordinal) ||
            operationId.EndsWith(".register", StringComparison.Ordinal)
                ? OperatorOperation.Create
                : operationId.EndsWith(".delete", StringComparison.Ordinal) ||
                  operationId.EndsWith(".revoke", StringComparison.Ordinal) ||
                  operationId.EndsWith(".deprovision", StringComparison.Ordinal)
                    ? OperatorOperation.Delete
                    : OperatorOperation.Update;
        return true;
    }
}
