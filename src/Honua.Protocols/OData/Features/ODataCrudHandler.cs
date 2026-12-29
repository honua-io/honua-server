// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData;

internal sealed class ODataCrudHandler(
    ODataCrudService crudService,
    ODataValidationService validationService,
    Honua.Infrastructure.Caching.IETagService etagService,
    FeatureMutationEventService mutationEventService)
{
    private static readonly HashSet<string> FeatureRequestContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/json"
    };

    private readonly ODataCrudService _crudService = crudService ?? throw new ArgumentNullException(nameof(crudService));
    private readonly ODataValidationService _validationService = validationService ?? throw new ArgumentNullException(nameof(validationService));
    private readonly Honua.Infrastructure.Caching.IETagService _etagService = etagService ?? throw new ArgumentNullException(nameof(etagService));
    private readonly FeatureMutationEventService _mutationEventService = mutationEventService ?? throw new ArgumentNullException(nameof(mutationEventService));

    // OData CRUD is an open-protocol edit surface and remains Community. Keep this
    // path on shared validation/authz/telemetry, but do not apply the FeatureServer Pro gate.

    public async Task<IResult> HandleGetSingleFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        [FromQuery(Name = "$select")] string? select = null,
        [FromQuery(Name = "$format")] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.Feature);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        if (ODataParsingUtilities.HasEmptyCommaSeparatedToken(select))
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InvalidQueryOption",
                "$select contains an empty field expression.");
        }

        var formatValidation = ODataRequestValidation.ValidateFormat(context, _validationService, format);
        if (formatValidation != null)
        {
            return formatValidation;
        }

        var layerValidation = await ValidateODataLayerAsync(context, layerId, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureQuery, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "query");
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);

        MetadataV2Object resource;
        try
        {
            resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, layerValidation.Resource!, effectiveToken).ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException ex)
        {
            return ODataUtilityService.CreateODataError(
                context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden);
        }

        if (ValidateSingleFeatureSelect(select, resource) is { } selectError)
        {
            return ODataUtilityService.CreateODataError(
                context, "InvalidQueryOption", selectError, StatusCodes.Status400BadRequest);
        }

        var storageLayerId = ODataV2Lookups.ResolveStorageLayerId(
            layerValidation.Snapshot!, layerValidation.Publication, resource)
            ?? throw new InvalidOperationException("The layer storage binding is not configured.");
        var reader = await context.RequestServices.GetRequiredService<ODataFeatureProviderResolver>()
            .ResolveReaderAsync(
                layerValidation.Snapshot!, layerValidation.Service, resource,
                layerValidation.Publication, storageLayerId, FeatureProviderReadOperation.Query,
                effectiveToken).ConfigureAwait(false);
        var result = await _crudService.GetFeatureAsync(
            layerId, objectId, baseUrl, reader, storageLayerId, resource, effectiveToken);
        if (result.IsSuccess && result.Data is Dictionary<string, object?> payload)
        {
            if (!string.IsNullOrWhiteSpace(result.ETag))
            {
                var ifMatch = context.Request.Headers.IfMatch.ToString();
                if (!string.IsNullOrWhiteSpace(ifMatch) &&
                    !_etagService.MatchesPrecondition(ifMatch, result.ETag))
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "PreconditionFailed",
                        "ETag does not match the current resource.",
                        StatusCodes.Status412PreconditionFailed);
                }

                var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
                if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
                    !_etagService.IsModified(ifNoneMatch, result.ETag))
                {
                    ODataUtilityService.SetODataHeaders(context, result.ETag);
                    return Results.StatusCode(StatusCodes.Status304NotModified);
                }

                payload["@odata.etag"] = result.ETag;
            }

            if (!string.IsNullOrWhiteSpace(select))
            {
                payload = ODataUtilityService.ApplySelect(payload, select);
                result = result with { Data = payload };
            }

            if (ODataUtilityService.ShouldIncludeContext(context.Request, format))
            {
                payload["@odata.context"] = ODataUtilityService.BuildContextUrl(
                    baseUrl,
                    "Features",
                    isSingle: true,
                    select: select);
            }

            ODataCrsUtilities.SetContentCrsHeader(context, resource.ReadSrid() ?? 4326);
            HonuaTelemetry.SetSuccess(activity);
        }

        return ODataUtilityService.CreateResultFromCrudResult(context, result, format);
    }

    private static string? ValidateSingleFeatureSelect(string? select, MetadataV2Object resource)
    {
        var fields = ODataUtilityService.ParseSelect(select);
        if (fields is null)
        {
            return null;
        }

        var visibleFields = resource.VisibleSchemaFields()
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknownField = fields.FirstOrDefault(field =>
            !ODataUtilityService.IsKeyProperty(field) &&
            !field.Equals("Geometry", StringComparison.OrdinalIgnoreCase) &&
            !visibleFields.Contains(field));

        return unknownField is null ? null : $"Unknown field in $select: {unknownField}";
    }

    public async Task<IResult> HandleGetFeatureReferenceAsync(
        HttpContext context,
        int layerId,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        var layerValidation = await ValidateODataLayerAsync(context, layerId, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);
        MetadataV2Object resource;
        try
        {
            resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, layerValidation.Resource!, effectiveToken).ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException ex)
        {
            return ODataUtilityService.CreateODataError(
                context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden);
        }

        var storageLayerId = ODataV2Lookups.ResolveStorageLayerId(
            layerValidation.Snapshot!, layerValidation.Publication, resource)
            ?? throw new InvalidOperationException("The layer storage binding is not configured.");
        var reader = await context.RequestServices.GetRequiredService<ODataFeatureProviderResolver>()
            .ResolveReaderAsync(
                layerValidation.Snapshot!, layerValidation.Service, resource,
                layerValidation.Publication, storageLayerId, FeatureProviderReadOperation.Query,
                effectiveToken).ConfigureAwait(false);
        var result = await _crudService.GetFeatureAsync(
            layerId, objectId, baseUrl, reader, storageLayerId, resource, effectiveToken);
        if (!result.IsSuccess)
        {
            return ODataUtilityService.CreateResultFromCrudResult(context, result);
        }

        // Emit both @odata.id and @odata.editLink so clients can auto-discover the
        // canonical URL for PATCH/PUT/DELETE per OData-JSON-Format §3.1.2. The two
        // links coincide for a standalone entity reference, but absent editLink
        // compliant clients skip optimistic-write paths.
        var selfLink = ODataUtilityService.CreateLocationHeader(baseUrl, layerId, objectId);
        var reference = new Dictionary<string, object?>
        {
            ["@odata.id"] = selfLink,
            ["@odata.editLink"] = selfLink
        };

        ODataUtilityService.SetODataHeaders(context);
        return Results.Json(
            reference,
            ODataJsonContext.Default.DictionaryStringObject,
            contentType: ODataUtilityService.GetODataContentType(context.Request, format: null));
    }

    public async Task<IResult> HandleGetFeatureValueAsync(
        HttpContext context,
        int layerId,
        long objectId,
        [FromQuery(Name = "$format")] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.FeatureValue);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        var formatValidation = ODataRequestValidation.ValidateFormat(context, _validationService, format);
        if (formatValidation != null)
        {
            return formatValidation;
        }

        var layerValidation = await ValidateODataLayerAsync(context, layerId, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        return ODataUtilityService.CreateODataError(
            context,
            "ResourceNotFound",
            "The $value path is only supported for primitive properties or media streams.",
            StatusCodes.Status404NotFound);
    }

    public async Task<IResult> HandleCreateFeatureAsync(
        HttpContext context,
        int? layerId,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        if (layerId.HasValue)
        {
            var layerValidation = await ValidateODataLayerWriteAccessAsync(context, layerId.Value, AuthorizationOperation.Insert, effectiveToken);
            if (!layerValidation.IsValid)
            {
                return layerValidation.ErrorResult!;
            }
        }
        else
        {
            var authorizationError = await RequireAnyODataWriteAccessBeforeBodyAsync(context, effectiveToken);
            if (authorizationError != null)
            {
                return authorizationError;
            }
        }

        var (request, readError) = await ReadFeatureRequestAsync(context, effectiveToken);
        return readError ?? await HandleCreateFeatureAsync(context, layerId, request!, cancellationToken);
    }

    public async Task<IResult> HandleCreateFeatureAsync(
        HttpContext context,
        int? layerId,
        [FromBody] ODataFeatureRequest request,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        var (isValid, errorMessage) = ODataUtilityService.ValidateFeatureRequest(request, "POST");
        if (!isValid)
        {
            return ODataUtilityService.CreateODataError(context, "InvalidRequest", errorMessage!);
        }

        if (!ODataFeaturePayloadParser.TryParse(request, out var payload, out var payloadError))
        {
            return ODataUtilityService.CreateODataError(context, "InvalidRequest", payloadError ?? "Invalid request body.");
        }

        if (payload.LayerId.HasValue && layerId.HasValue && payload.LayerId.Value != layerId.Value)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InvalidRequest",
                "LayerId in payload does not match route.");
        }

        var resolvedLayerId = layerId ?? payload.LayerId;
        if (!resolvedLayerId.HasValue)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InvalidRequest",
                "LayerId is required when creating a feature.");
        }

        var layerValidation = await ValidateODataLayerWriteAccessAsync(context, resolvedLayerId.Value, AuthorizationOperation.Insert, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        var providerWriteError = await RejectUnsupportedProviderWriteAsync(
            context, resolvedLayerId.Value, layerValidation, effectiveToken).ConfigureAwait(false);
        if (providerWriteError is not null)
        {
            return providerWriteError;
        }

        var (createStorageLayerId, createStorageError) = ResolveWriteStorageLayerId(
            context, resolvedLayerId.Value, layerValidation);
        if (createStorageError is not null)
        {
            return createStorageError;
        }

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureEdit, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "create");
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, resolvedLayerId.Value);

        var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);

        var createOutboxScopeData = await _mutationEventService.ResolveOutboxScopeAsync(
            context,
            createStorageLayerId,
            HonuaTelemetry.Protocols.OData,
            serviceProtocol: ODataProtocolConstants.ProtocolName,
            // Metadata V2 carries the canonical resource SRID used by the outbox
            // enrichment fallback when mutation WKB carries no embedded SRID.
            layerSrid: ResolveLayerSrid(layerValidation),
            // GeometrySpecified tracks whether the request body explicitly carried a
            // Geometry property; without this hint the outbox would default to false
            // even when the create request set geometry. The inline publish path on
            // non-outbox deployments doesn't pass geometryChanged for OData CRUD
            // either, so this also closes that legacy gap on the dispatcher side.
            geometryChanged: payload.GeometrySpecified,
            cancellationToken: effectiveToken).ConfigureAwait(false);
        var (createCallerSchema, createSchemaError) = await ResolveMutationSchemaAsync(
            context, layerValidation.Resource!, effectiveToken).ConfigureAwait(false);
        if (createSchemaError is not null)
        {
            return createSchemaError;
        }

        ODataCrudResult<Dictionary<string, object?>> result;
        using (Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(createOutboxScopeData))
        {
            var reader = await ResolveMutationReaderAsync(
                new AuthorizedReadBinding(context, layerValidation, createStorageLayerId), effectiveToken).ConfigureAwait(false);
            result = await _crudService.CreateFeatureAsync(new ODataCreateRequest(
                resolvedLayerId.Value, payload, baseUrl, createStorageLayerId,
                layerValidation.Resource, reader)
            {
                CallerSchema = createCallerSchema,
                Ieee754Compatible = ODataProtocolHeaders.IsIeee754CompatibleMediaType(context.Request.ContentType),
                ReadbackMode = await ResolveUpdateReadbackModeAsync(context, layerValidation, effectiveToken).ConfigureAwait(false)
            }, effectiveToken);
        }
        if (result.IsSuccess)
        {
            var preferMinimal = ODataUtilityService.ShouldReturnMinimal(context.Request.Headers["Prefer"].ToString());
            var hasCreatedObjectId = TryExtractObjectId(result.Data, out var createdObjectId);

            if (!preferMinimal && result.Data is Dictionary<string, object?> createdPayload)
            {
                if (!string.IsNullOrWhiteSpace(result.ETag))
                {
                    createdPayload["@odata.etag"] = result.ETag;
                }

                if (ODataUtilityService.ShouldIncludeContext(context.Request, format: null))
                {
                    createdPayload["@odata.context"] = ODataUtilityService.BuildContextUrl(
                        baseUrl,
                        "Features",
                        isSingle: true);
                }
            }

            if (preferMinimal)
            {
                context.Response.Headers["Preference-Applied"] = "return=minimal";
                result = result with { StatusCode = StatusCodes.Status204NoContent, Data = null };
            }

            if (!ODataBatchContext.ShouldSuppressMutationSideEffects(context))
            {
                await _mutationEventService.InvalidateStorageLayerAsync(createStorageLayerId, CancellationToken.None);
                if (hasCreatedObjectId)
                {
                    await _mutationEventService.PublishAsync(
                        context,
                        resolvedLayerId.Value,
                        createdObjectId,
                        "create",
                        HonuaTelemetry.Protocols.OData,
                        CancellationToken.None,
                        mutationFeature: result.MutationFeature,
                        serviceProtocol: ODataProtocolConstants.ProtocolName).ConfigureAwait(false);
                }
            }
            else
            {
                ODataBatchContext.RecordMutatedStorageLayerId(context, createStorageLayerId);
            }
            HonuaTelemetry.SetSuccess(activity);
        }
        else
        {
            RecordCrudFailure(activity, result.ErrorMessage);
        }

        return ODataUtilityService.CreateResultFromCrudResult(context, result);
    }

    public async Task<IResult> HandleUpdateFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        var layerValidation = await ValidateODataLayerWriteAccessAsync(context, layerId, AuthorizationOperation.Update, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }

        var (request, readError) = await ReadFeatureRequestAsync(context, effectiveToken);
        return readError ?? await HandleUpdateFeatureAsync(context, layerId, objectId, request!, cancellationToken);
    }

    public async Task<IResult> HandleUpdateFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        [FromBody] ODataFeatureRequest request,
        CancellationToken cancellationToken = default)
        => await HandleUpdateFeatureAsync(
            context,
            layerId,
            objectId,
            request,
            replace: false,
            cancellationToken).ConfigureAwait(false);

    public async Task<IResult> HandleReplaceFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        // Replace modifies an existing feature, so it authorizes as an Update (BH3-001/BH3-014).
        var layerValidation = await ValidateODataLayerWriteAccessAsync(context, layerId, AuthorizationOperation.Update, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }

        var (request, readError) = await ReadFeatureRequestAsync(context, effectiveToken);
        return readError ?? await HandleReplaceFeatureAsync(context, layerId, objectId, request!, cancellationToken);
    }

    public async Task<IResult> HandleReplaceFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        [FromBody] ODataFeatureRequest request,
        CancellationToken cancellationToken = default)
        => await HandleUpdateFeatureAsync(
            context,
            layerId,
            objectId,
            request,
            replace: true,
            cancellationToken).ConfigureAwait(false);

    private async Task<IResult> HandleUpdateFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        ODataFeatureRequest request,
        bool replace,
        CancellationToken cancellationToken)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        var method = replace ? "PUT" : "PATCH";
        var (isValid, errorMessage) = ODataUtilityService.ValidateFeatureRequest(request, method);
        if (!isValid)
        {
            return ODataUtilityService.CreateODataError(context, "InvalidRequest", errorMessage!);
        }

        if (!ODataFeaturePayloadParser.TryParse(request, out var payload, out var payloadError))
        {
            return ODataUtilityService.CreateODataError(context, "InvalidRequest", payloadError ?? "Invalid request body.");
        }

        if (payload.LayerId.HasValue && payload.LayerId.Value != layerId)
        {
            return ODataUtilityService.CreateODataError(context, "InvalidRequest", "LayerId in payload does not match route.");
        }

        if (payload.ObjectId.HasValue && payload.ObjectId.Value != objectId)
        {
            return ODataUtilityService.CreateODataError(context, "InvalidRequest", "ObjectId in payload does not match route.");
        }

        var layerValidation = await ValidateODataLayerWriteAccessAsync(context, layerId, AuthorizationOperation.Update, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        var providerWriteError = await RejectUnsupportedProviderWriteAsync(
            context, layerId, layerValidation, effectiveToken).ConfigureAwait(false);
        if (providerWriteError is not null)
        {
            return providerWriteError;
        }

        var (updateStorageLayerId, updateStorageError) = ResolveWriteStorageLayerId(
            context, layerId, layerValidation);
        if (updateStorageError is not null)
        {
            return updateStorageError;
        }

        // Collaborative-editing lease enforcement: a feature another editor
        // holds a lease on cannot be replaced or merged out from under them, on this surface as
        // much as on GeoServices applyEdits and OGC API Features.
        var lockConflict = await EvaluateVisibleFeatureLockAsync(
            context, layerValidation, layerId, updateStorageLayerId, objectId, "update", effectiveToken).ConfigureAwait(false);
        if (lockConflict is not null)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "FeatureLocked",
                lockConflict,
                statusCode: 423);
        }

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureEdit, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, replace ? "replace" : "update");
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);

        var ifMatch = context.Request.Headers.IfMatch.ToString();
        var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
        // PATCH preserves omitted geometry, so GeometrySpecified is the right intent
        // signal — relying on the post-mutation snapshot would over-report PATCH
        // attribute-only updates as geometry changes because the merged feature still
        // carries the prior WKB. PUT (replace) re-sets geometry to whatever the body
        // carries (or null if absent), so a body-less PUT clears any existing
        // geometry. Mark replace operations as a geometry change so consumers see
        // the cleared state without an extra pre-fetch of the existing row; the
        // benign over-report is PUT-with-no-body-geometry against a feature that
        // was already null, which is acceptable per the spec hint that
        // GeometryChanged is a best-effort delta signal.
        var updateOutboxScopeData = await _mutationEventService.ResolveOutboxScopeAsync(
            context,
            updateStorageLayerId,
            HonuaTelemetry.Protocols.OData,
            serviceProtocol: ODataProtocolConstants.ProtocolName,
            // Metadata V2 carries the canonical resource SRID used by the outbox
            // enrichment fallback when mutation WKB carries no embedded SRID.
            layerSrid: ResolveLayerSrid(layerValidation),
            geometryChanged: replace || payload.GeometrySpecified,
            cancellationToken: effectiveToken).ConfigureAwait(false);
        var (updateCallerSchema, updateSchemaError) = await ResolveMutationSchemaAsync(
            context, layerValidation.Resource!, effectiveToken).ConfigureAwait(false);
        if (updateSchemaError is not null)
        {
            return updateSchemaError;
        }

        ODataCrudResult<Dictionary<string, object?>> result;
        using (Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(updateOutboxScopeData))
        {
            var reader = await ResolveMutationReaderAsync(
                new AuthorizedReadBinding(context, layerValidation, updateStorageLayerId), effectiveToken).ConfigureAwait(false);
            result = await _crudService.UpdateFeatureAsync(new ODataUpdateRequest(
                layerId, objectId, payload, baseUrl, ifMatch, ifNoneMatch, updateStorageLayerId,
                replace, layerValidation.Resource, reader)
            {
                BodyETag = ReadBodyETag(context.Request, payload),
                Ieee754Compatible = ODataProtocolHeaders.IsIeee754CompatibleMediaType(context.Request.ContentType),
                CallerSchema = updateCallerSchema,
                ReadbackMode = await ResolveUpdateReadbackModeAsync(context, layerValidation, effectiveToken).ConfigureAwait(false)
            }, effectiveToken);
        }
        if (result.IsSuccess)
        {
            var preferMinimal = ODataUtilityService.ShouldReturnMinimal(context.Request.Headers["Prefer"].ToString());

            if (!preferMinimal && result.Data is Dictionary<string, object?> updatedPayload)
            {
                if (!string.IsNullOrWhiteSpace(result.ETag))
                {
                    updatedPayload["@odata.etag"] = result.ETag;
                }

                if (ODataUtilityService.ShouldIncludeContext(context.Request, format: null))
                {
                    updatedPayload["@odata.context"] = ODataUtilityService.BuildContextUrl(
                        baseUrl,
                        "Features",
                        isSingle: true);
                }
            }

            if (preferMinimal)
            {
                context.Response.Headers["Preference-Applied"] = "return=minimal";
                result = result with { StatusCode = StatusCodes.Status204NoContent, Data = null };
            }

            if (!ODataBatchContext.ShouldSuppressMutationSideEffects(context))
            {
                await _mutationEventService.InvalidateStorageLayerAsync(updateStorageLayerId, CancellationToken.None);
                // Inline publish on non-outbox backends. Mirror the outbox scope's
                // geometry-change formula so consumers see a consistent contract: PUT
                // (replace) always reports GeometryChanged=true because the operation
                // either supplies new geometry or clears existing geometry, while PATCH
                // honors the request-intent flag from the body.
                await _mutationEventService.PublishAsync(
                    context,
                    layerId,
                    objectId,
                    replace ? "replace" : "update",
                    HonuaTelemetry.Protocols.OData,
                    CancellationToken.None,
                    mutationFeature: result.MutationFeature,
                    serviceProtocol: ODataProtocolConstants.ProtocolName,
                    geometryChanged: replace || payload.GeometrySpecified).ConfigureAwait(false);
            }
            else
            {
                ODataBatchContext.RecordMutatedStorageLayerId(context, updateStorageLayerId);
            }
            HonuaTelemetry.SetSuccess(activity);
        }
        else
        {
            RecordCrudFailure(activity, result.ErrorMessage);
        }

        return ODataUtilityService.CreateResultFromCrudResult(context, result);
    }

    public async Task<IResult> HandleDeleteFeatureAsync(
        HttpContext context,
        int layerId,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

        var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
            context,
            _validationService,
            AllowedQueryParameters.None);
        if (queryValidation != null)
        {
            return queryValidation;
        }

        var layerValidation = await ValidateODataLayerWriteAccessAsync(context, layerId, AuthorizationOperation.Delete, effectiveToken);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        var providerWriteError = await RejectUnsupportedProviderWriteAsync(
            context, layerId, layerValidation, effectiveToken).ConfigureAwait(false);
        if (providerWriteError is not null)
        {
            return providerWriteError;
        }

        var (deleteStorageLayerId, deleteStorageError) = ResolveWriteStorageLayerId(
            context, layerId, layerValidation);
        if (deleteStorageError is not null)
        {
            return deleteStorageError;
        }

        // Collaborative-editing lease enforcement: a feature another editor
        // holds a lease on cannot be deleted out from under them, on this surface as
        // much as on GeoServices applyEdits and OGC API Features.
        var lockConflict = await EvaluateVisibleFeatureLockAsync(
            context, layerValidation, layerId, deleteStorageLayerId, objectId, "delete", effectiveToken).ConfigureAwait(false);
        if (lockConflict is not null)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "FeatureLocked",
                lockConflict,
                statusCode: 423);
        }

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureEdit, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "delete");
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var ifMatch = context.Request.Headers.IfMatch.ToString();
        var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
        var deleteOutboxScopeData = await _mutationEventService.ResolveOutboxScopeAsync(
            context,
            deleteStorageLayerId,
            HonuaTelemetry.Protocols.OData,
            serviceProtocol: ODataProtocolConstants.ProtocolName,
            // Delete events have no after-image, so the geodesy invariant guard in
            // PublishAsync strips the paired geometry/geometryCrs anyway, but
            // threading layerSrid keeps every OData outbox scope site uniform with
            // the OGC/WFS/FeatureServer/gRPC handlers.
            layerSrid: ResolveLayerSrid(layerValidation),
            cancellationToken: effectiveToken).ConfigureAwait(false);
        ODataCrudResult<object> result;
        using (Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(deleteOutboxScopeData))
        {
            var reader = await ResolveMutationReaderAsync(
                new AuthorizedReadBinding(context, layerValidation, deleteStorageLayerId), effectiveToken).ConfigureAwait(false);
            result = await _crudService.DeleteFeatureAsync(new ODataDeleteRequest(
                layerId, objectId, ifMatch, ifNoneMatch, deleteStorageLayerId,
                layerValidation.Resource, reader), effectiveToken);
        }
        if (result.IsSuccess)
        {
            if (!ODataBatchContext.ShouldSuppressMutationSideEffects(context))
            {
                await _mutationEventService.InvalidateStorageLayerAsync(deleteStorageLayerId, CancellationToken.None);
                await _mutationEventService.PublishAsync(
                    context,
                    layerId,
                    objectId,
                    "delete",
                    HonuaTelemetry.Protocols.OData,
                    CancellationToken.None,
                    mutationFeature: result.MutationFeature,
                    serviceProtocol: ODataProtocolConstants.ProtocolName).ConfigureAwait(false);
            }
            else
            {
                ODataBatchContext.RecordMutatedStorageLayerId(context, deleteStorageLayerId);
            }
            HonuaTelemetry.SetSuccess(activity);
        }
        else
        {
            RecordCrudFailure(activity, result.ErrorMessage);
        }

        return ODataUtilityService.CreateResultFromCrudResult(context, result);
    }

    private static string? ReadBodyETag(HttpRequest request, ParsedFeaturePayload payload)
        => ODataProtocolHeaders.IsPayloadBeforeV401(
            request.Headers[ODataProtocolHeaders.ODataVersionHeader],
            request.Headers[ODataProtocolHeaders.ODataMaxVersionHeader]) ? null : payload.ETag;

    private static async Task<(ODataFeatureRequest? Request, IResult? Error)> ReadFeatureRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var contentTypeError = ValidateFeatureRequestContentType(context);
            if (contentTypeError is not null)
            {
                return (null, contentTypeError);
            }

            var bodyRead = await RequestBodySizeGuard.ReadUtf8TextAsync(
                context,
                RequestBodySizeGuard.ResolveMaxBodyBytes(context),
                cancellationToken).ConfigureAwait(false);
            if (bodyRead.TooLarge)
            {
                return (null, bodyRead.ErrorResult);
            }

            var request = JsonSerializer.Deserialize(
                bodyRead.Body ?? string.Empty,
                ODataJsonContext.Default.ODataFeatureRequest);
            if (request == null)
            {
                return (null, ODataUtilityService.CreateODataError(
                    context,
                    "InvalidRequest",
                    "Invalid request body."));
            }

            return (request, null);
        }
        catch (JsonException)
        {
            return (null, ODataUtilityService.CreateODataError(
                context,
                "InvalidRequest",
                "Request body must be valid JSON."));
        }
        catch (NotSupportedException)
        {
            return (null, ODataUtilityService.CreateODataError(
                context,
                "InvalidRequest",
                "Request body must be valid JSON."));
        }
    }

    private static IResult? ValidateFeatureRequestContentType(HttpContext context)
    {
        if (context.Request.ContentLength is 0)
        {
            return null;
        }

        var contentType = context.Request.ContentType;
        var mediaType = string.IsNullOrWhiteSpace(contentType)
            ? null
            : contentType.Split(';', 2)[0].Trim();

        if (!string.IsNullOrWhiteSpace(mediaType) &&
            FeatureRequestContentTypes.Contains(mediaType))
        {
            return null;
        }

        return ValidationErrorHelpers.CreateUnsupportedMediaType(
            context,
            string.IsNullOrWhiteSpace(mediaType) ? "(missing)" : mediaType,
            FeatureRequestContentTypes);
    }

    private static async Task<IResult?> RequireAnyODataWriteAccessBeforeBodyAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        // V2 path: walk the metadata-v2 graph snapshot, pick the OData-enabled
        // publications via the BuildPrimaryServiceMapV2 tie-break, and run the V2
        // resource-data-editor RBAC check. Mirrors the v1 RequireLayerDataEditorAsync
        // walk but stays entirely on MetadataV2Object / MetadataV2Service.
        var provider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var primaryServices = LayerValidationHelpers.BuildPrimaryServiceMapByResourceV2(snapshot, ODataProtocolConstants.ProtocolName);
        IResult? firstError = null;

        // Iterate publications in a deterministic order (LayerIndex asc, then ObjectId) so the
        // first encountered authorized publication wins, matching the v1 walk.
        var publications = snapshot.Graph.Publications
            .Where(static p => p.LayerIndex.HasValue)
            .OrderBy(static p => p.LayerIndex!.Value)
            .ThenBy(static p => p.ObjectId, StringComparer.Ordinal)
            .ToArray();

        foreach (var publication in publications)
        {
            if (string.IsNullOrWhiteSpace(publication.ObjectId) ||
                !primaryServices.TryGetValue(publication.ObjectId, out var service) ||
                !string.Equals(service.Metadata.Id, publication.ServiceId, StringComparison.OrdinalIgnoreCase) ||
                !ODataProtocolConstants.IsEnabled(service, publication))
            {
                continue;
            }

            var resource = snapshot.ResolveResource(publication);
            if (!snapshot.IsRoutable(publication))
            {
                continue;
            }

            var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                resource!,
                service,
                cancellationToken).ConfigureAwait(false);
            if (rbacError == null)
            {
                return null;
            }

            firstError ??= rbacError;
        }

        return firstError ?? ODataUtilityService.CreateODataError(
            context,
            "ResourceNotFound",
            "No OData collections are available.",
            StatusCodes.Status404NotFound);
    }

    private static Task<LayerValidationHelpers.MetadataV2ValidationResult> ValidateODataLayerAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken)
        => LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId,
            LayerValidationHelpers.ValidationProtocol.OData,
            requiredProtocol: ODataProtocolConstants.ProtocolName,
            cancellationToken: cancellationToken);

    // Per-operation OData write authorization (BH3-001/BH3-014): each CRUD verb passes its
    // canonical operation (POST=Insert, PATCH/PUT/Replace=Update, DELETE=Delete) so an
    // insert-only grantee cannot Update or Delete and vice-versa.
    private static Task<LayerValidationHelpers.MetadataV2ValidationResult> ValidateODataLayerWriteAccessAsync(
        HttpContext context,
        int layerId,
        AuthorizationOperation operation,
        CancellationToken cancellationToken)
        => LayerValidationHelpers.ValidateLayerWriteAccessV2Async(
            context,
            layerId,
            LayerValidationHelpers.ValidationProtocol.OData,
            ODataProtocolConstants.ProtocolName,
            operation,
            cancellationToken);

    private sealed record AuthorizedReadBinding(HttpContext Context,
        LayerValidationHelpers.MetadataV2ValidationResult Validation, int StorageLayerId);

    private static async Task<(MetadataV2Object? Schema, IResult? Error)> ResolveMutationSchemaAsync(
        HttpContext context,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false), null);
        }
        catch (ResourceAccessDeniedException ex)
        {
            return (null, ODataUtilityService.CreateODataError(
                context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden));
        }
    }

    private static async Task<ODataReadbackMode> ResolveUpdateReadbackModeAsync(
        HttpContext context,
        LayerValidationHelpers.MetadataV2ValidationResult layerValidation,
        CancellationToken cancellationToken)
    {
        if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                context, layerValidation.Resource!, layerValidation.Service, AuthorizationOperation.Query, cancellationToken)
            .ConfigureAwait(false))
        {
            return ODataReadbackMode.AcknowledgementOnly;
        }

        return await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                context, layerValidation.Resource!, cancellationToken)
            .ConfigureAwait(false) is not null
            ? ODataReadbackMode.Full
            : ODataReadbackMode.AcknowledgementOnly;
    }

    private static Task<IFeatureReader> ResolveMutationReaderAsync(
        AuthorizedReadBinding binding, CancellationToken cancellationToken)
        => binding.Context.RequestServices.GetRequiredService<ODataFeatureProviderResolver>().ResolveReaderAsync(
            binding.Validation.Snapshot!, binding.Validation.Service, binding.Validation.Resource!,
            binding.Validation.Publication, binding.StorageLayerId, FeatureProviderReadOperation.Query,
            cancellationToken);

    // A lease on a row the caller cannot see falls through to the normal 404, because a 423 would reveal that the hidden row exists and who holds it.
    [RequiresPublishedLayerScope]
    private static async Task<string?> EvaluateVisibleFeatureLockAsync(
        HttpContext context,
        LayerValidationHelpers.MetadataV2ValidationResult layerValidation,
        int layerId,
        int storageLayerId,
        long objectId,
        string operation,
        CancellationToken cancellationToken)
    {
        var locks = context.RequestServices.GetService<IFeatureLockService>();
        if (!await FeatureEditLockEnforcement.IsEvaluationRequiredAsync(locks, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var reader = context.RequestServices.GetService<IFeatureReader>();
        if (reader is not null && !(await reader.GetAsync(storageLayerId, objectId, cancellationToken).ConfigureAwait(false)).HasValue)
        {
            return null;
        }

        var conflict = await FeatureEditLockEnforcement.EvaluateRequestAsync(
            context,
            FeatureEditLockEnforcement.ResolveServiceName(layerValidation.Service, layerValidation.Publication),
            FeatureEditLockEnforcement.ResolveLayerId(layerValidation.Publication, layerId),
            objectId,
            operation,
            cancellationToken).ConfigureAwait(false);

        return conflict is null ? null : FeatureEditLockEnforcement.Describe(conflict);
    }

    private static int ResolveLayerSrid(LayerValidationHelpers.MetadataV2ValidationResult layerValidation)
        => layerValidation.Resource!.ReadSrid() ?? SpatialReference.WGS84.ToSrid();

    private static (int StorageLayerId, IResult? Error) ResolveWriteStorageLayerId(
        HttpContext context,
        int layerId,
        LayerValidationHelpers.MetadataV2ValidationResult layerValidation)
    {
        var storageLayerId = ODataV2Lookups.ResolveStorageLayerId(
            layerValidation.Snapshot!,
            layerValidation.Publication,
            layerValidation.Resource!);
        return storageLayerId.HasValue
            ? (storageLayerId.Value, null)
            : (default, ODataUtilityService.CreateODataError(
                context,
                "InternalServerError",
                $"Layer {layerId} storage binding is not configured.",
                StatusCodes.Status500InternalServerError));
    }

    private static async Task<IResult?> RejectUnsupportedProviderWriteAsync(
        HttpContext context,
        int layerId,
        LayerValidationHelpers.MetadataV2ValidationResult layerValidation,
        CancellationToken cancellationToken)
    {
        var resolver = context.RequestServices.GetService<ODataFeatureProviderResolver>();
        if (resolver is null)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InternalServerError",
                "Feature provider routing is not configured.",
                StatusCodes.Status500InternalServerError);
        }

        var storageLayerId = ODataV2Lookups.ResolveStorageLayerId(
            layerValidation.Snapshot!,
            layerValidation.Publication,
            layerValidation.Resource!);
        if (!storageLayerId.HasValue)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InternalServerError",
                $"Layer {layerId} storage binding is not configured.",
                StatusCodes.Status500InternalServerError);
        }

        var support = await resolver.CheckWriteSupportAsync(
            layerValidation.Snapshot!,
            layerValidation.Service,
            layerValidation.Resource!,
            layerValidation.Publication,
            storageLayerId.Value,
            cancellationToken).ConfigureAwait(false);
        return support.Supported
            ? null
            : ODataUtilityService.CreateODataError(
                context,
                "ProviderWriteNotSupported",
                support.ErrorMessage!,
                StatusCodes.Status501NotImplemented);
    }

    private static bool TryExtractObjectId(object? payload, out long objectId)
    {
        objectId = 0;
        if (payload is not Dictionary<string, object?> dictionary)
        {
            return false;
        }

        if (!dictionary.TryGetValue("ObjectId", out var value) ||
            value == null)
        {
            return false;
        }

        return value switch
        {
            long l => (objectId = l) >= 0,
            int i => (objectId = i) >= 0,
            string s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out objectId),
            _ => long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out objectId)
        };
    }

    private static void RecordCrudFailure(Activity? activity, string? message)
    {
        var detail = string.IsNullOrWhiteSpace(message)
            ? "OData write request failed."
            : message;
        HonuaTelemetry.RecordException(activity, new InvalidOperationException(detail));
    }
}
