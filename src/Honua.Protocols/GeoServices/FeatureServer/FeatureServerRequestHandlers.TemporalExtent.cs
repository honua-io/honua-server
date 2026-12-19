// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.ServiceDefaults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleTemporalExtent(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.temporalExtent");
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.FeatureServer);
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.LayerMetadata, out var paramError))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid query parameters",
                [paramError ?? "Invalid query parameter."]);
        }

        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        resource = await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);

        // Discovery is opt-in (docs/gis/temporal-animation-api.md): a layer is
        // exposed via temporalExtent only when an explicit start-time field has
        // been configured on the V2 resource's temporal extension. The shared
        // TryResolveTemporalRangeV2Async helper does NOT fall back to scanning
        // attribute schemas for a date field — that opt-in gate is enforced
        // here and via HasOptInTemporalFields. WMS/WMTS already gate on the
        // same condition before calling the helper.
        if (!TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(resource, out var fields))
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not configured as time-aware.");
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        if (storageLayerId is null)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
        }

        TemporalExtentHelpers.MetadataV2TemporalRange? temporalRange;
        try
        {
            var featureReader = await ResolveAnalyticsFeatureReaderAsync(
                context, snapshot, service, resource, publication, storageLayerId.Value, cancellationToken).ConfigureAwait(false);
            temporalRange = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
                resource,
                storageLayerId.Value,
                featureReader,
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "temporalExtent is not supported by the configured feature provider for this layer.");
        }

        if (temporalRange is null)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not configured as time-aware.");
        }

        var range = temporalRange.Value;
        DateTimeOffset? max = range.Max is { } rangeMax ? TemporalExtentResult.CeilingToMillisecond(rangeMax) : null;
        var response = new TemporalExtentResponse
        {
            LayerId = layerId,
            LayerName = resource.Metadata.Name,
            StartTimeField = range.StartFieldName,
            EndTimeField = range.EndFieldName,
            Min = range.Min?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            Max = max?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            MinEpochMs = range.Min?.ToUnixTimeMilliseconds(),
            MaxEpochMs = max?.ToUnixTimeMilliseconds()
        };

        activity?.SetTag("featureserver.temporal.has_extent", range.HasExtent);
        return Results.Json(
            response,
            FeatureServerJsonContext.Default.TemporalExtentResponse,
            contentType: "application/json");
    }
}
