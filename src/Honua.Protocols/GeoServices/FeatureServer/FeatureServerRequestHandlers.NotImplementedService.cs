// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;

namespace Honua.Protocols.GeoServices.FeatureServer;

// Contingent values, shared templates, HTML pop-ups, and the image resource return an empty spec-shaped document so GSR clients see that no such configuration exists.
internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleQueryContingentValues(
        string serviceId,
        HttpContext context)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "queryContingentValues",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var formatError = ValidateJsonOnlyFormat(context);
        if (formatError != null)
        {
            return formatError;
        }

        // Resolve the service and its accessible layers through the shared validation/access
        // pipeline, then project each layer's Metadata v2 contingent value groups onto the GSR
        // queryContingentValues definition shape. Layers without contingent values, and services
        // with none at all, yield an empty contingentValuesDefinitions collection.
        var (accessibleLayers, accessError) = await ResolveAccessibleServiceLayersAsync(serviceId, context);
        if (accessError != null)
        {
            return accessError;
        }

        var definitions = await MapVisibleContingentValuesAsync(context, accessibleLayers!).ConfigureAwait(false);

        scope.SetSuccess(definitions.Length);
        return Results.Json(
            new QueryContingentValuesResponse { ContingentValuesDefinitions = definitions },
            FeatureServerJsonContext.Default.QueryContingentValuesResponse,
            contentType: "application/json");
    }

    private static async Task<ContingentValuesDefinition[]> MapVisibleContingentValuesAsync(
        HttpContext context, (int PublicLayerId, MetadataV2Object Resource)[] layers)
    {
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var definitions = new List<ContingentValuesDefinition>();
        foreach (var layer in layers)
        {
            var groups = await VisibleContingentValueGroupsAsync(context, layer.Resource, cancellationToken).ConfigureAwait(false);
            if (GeoServicesContingentValueMapper.Map(layer.PublicLayerId, groups) is { } definition)
            {
                definitions.Add(definition);
            }
        }

        return [.. definitions.OrderBy(definition => definition.Id)];
    }

    // A group over a hidden or caller-masked field would name that field and list its values.
    private static async Task<IReadOnlyList<MetadataV2ContingentValueGroup>> VisibleContingentValueGroupsAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        var withheld = await GeoServicesWithheldFields.WithheldFieldNamesAsync(context, resource, cancellationToken)
            .ConfigureAwait(false);
        return [.. resource.ContingentValueGroups.Where(group => !group.Fields.Any(field => withheld.Contains(field.Trim())))];
    }

    private static async Task<IResult> HandleSharedTemplates(
        string serviceId,
        HttpContext context)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "sharedTemplates",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var formatError = ValidateJsonOnlyFormat(context);
        if (formatError != null)
        {
            return formatError;
        }

        var accessError = await RequireServiceReadAccessAsync(serviceId, context, AuthorizationOperation.Metadata);
        if (accessError != null)
        {
            return accessError;
        }

        scope.SetSuccess(0);
        return Results.Json(
            new SharedTemplatesResponse(),
            FeatureServerJsonContext.Default.SharedTemplatesResponse,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleSharedTemplatesQuery(
        string serviceId,
        HttpContext context)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "sharedTemplates.query",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var accessError = await RequireServiceReadAccessAsync(serviceId, context, AuthorizationOperation.Metadata);
        if (accessError != null)
        {
            return accessError;
        }

        scope.SetSuccess(0);
        return Results.Json(
            new SharedTemplatesResponse(),
            FeatureServerJsonContext.Default.SharedTemplatesResponse,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleSharedTemplatesAdd(
        string serviceId,
        HttpContext context)
        => await RejectSharedTemplateMutationAsync(serviceId, "add", context);

    private static async Task<IResult> HandleSharedTemplatesUpdate(
        string serviceId,
        HttpContext context)
        => await RejectSharedTemplateMutationAsync(serviceId, "update", context);

    private static async Task<IResult> HandleSharedTemplatesDelete(
        string serviceId,
        HttpContext context)
        => await RejectSharedTemplateMutationAsync(serviceId, "delete", context);

    private static async Task<IResult> RejectSharedTemplateMutationAsync(
        string serviceId,
        string operation,
        HttpContext context)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            $"sharedTemplates.{operation}",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        // Resolve the service (and enforce write access) so callers receive a 404 for
        // unknown services and a 401/403 for unauthorized callers, exactly as a real
        // mutation would. We then honestly reject the operation: Honua does not persist
        // shared editing templates, so there is nothing to add/update/delete.
        var accessError = await RequireServiceWriteAccessBeforeBodyAsync(
            serviceId, context, GetTimeoutAwareCancellationToken(context));
        if (accessError != null)
        {
            return accessError;
        }

        scope.WithTag("honua.result", "not_supported");
        return StandardErrorHelpers.CreateBadRequest(
            context,
            "Shared template editing is not supported by this service.",
            ["This server does not persist shared editing templates; the sharedTemplates collection is always empty."]);
    }

    private static async Task<IResult> HandleServiceHtmlPopup(
        string serviceId,
        HttpContext context)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "htmlPopup",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var accessError = await RequireServiceReadAccessAsync(serviceId, context, AuthorizationOperation.Metadata);
        if (accessError != null)
        {
            return accessError;
        }

        scope.SetSuccess(0);
        return Results.Json(
            new HtmlPopupResponse(),
            FeatureServerJsonContext.Default.HtmlPopupResponse,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleServiceImage(
        string serviceId,
        HttpContext context)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "image",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var accessError = await RequireServiceReadAccessAsync(serviceId, context, AuthorizationOperation.Query);
        if (accessError != null)
        {
            return accessError;
        }

        // The GSR image resource streams an author-attached image for a feature. Honua
        // has no per-feature image asset store at the service level, so there is no image
        // to return. Respond honestly (rather than fabricating a placeholder image).
        scope.WithTag("honua.result", "not_supported");
        return StandardErrorHelpers.CreateNotFound(
            context,
            "No image resource is available for this feature service.",
            ["This server does not store author-attached feature images served by the FeatureServer image resource."]);
    }

    private static async Task<IResult?> RequireServiceReadAccessAsync(
        string serviceId,
        HttpContext context,
        AuthorizationOperation operation)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var allPairs = GetRoutableServicePublicationsV2(service, snapshot, context);

        return await AccessPolicyHelpers.RequireAnyResourceAccessAsync(
            context,
            allPairs.Select(pair => pair.Resource),
            service,
            operation,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<((int PublicLayerId, MetadataV2Object Resource)[]? Layers, IResult? Error)>
        ResolveAccessibleServiceLayersAsync(string serviceId, HttpContext context)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return (null, serviceValidationResult.ErrorResult!);
        }

        var service = serviceValidationResult.Service!;
        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var allPairs = GetRoutableServicePublicationsV2(service, snapshot, context);

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            allPairs.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(allPairs.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return (null, accessError);
        }

        var layers = allPairs
            .Where(pair => access.IsAccessible(pair.Resource))
            .Select(pair => (
                PublicLayerId: pair.Publication.LayerIndex ?? snapshot.ResolveStorageLayerId(pair.Resource) ?? -1,
                pair.Publication,
                pair.Resource))
            .Where(pair => pair.PublicLayerId >= 0)
            .GroupBy(static pair => pair.PublicLayerId)
            .Select(static group => group
                .OrderByDescending(static pair => ServiceProtocols.IsPreferredPublicationType(
                    ServiceProtocols.FeatureServer, pair.Publication.PublicationType))
                .ThenBy(static pair => pair.Publication.Metadata.Id, StringComparer.Ordinal)
                .First())
            .Select(static pair => (pair.PublicLayerId, pair.Resource))
            .ToArray();

        return (layers, null);
    }

    private static IResult? ValidateJsonOnlyFormat(HttpContext context)
    {
        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        return null;
    }
}
