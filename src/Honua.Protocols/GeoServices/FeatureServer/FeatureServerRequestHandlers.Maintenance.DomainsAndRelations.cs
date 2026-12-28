// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleQueryDomains(
        string serviceId,
        HttpContext context,
        [FromServices] ICommonQueryValidator queryValidator)
    {
        var cancellationToken = GetTimeoutAwareCancellationToken(context);

        // GSR services accept BOTH GET and POST for queryDomains; clients POST large
        // layers arrays that exceed URL limits. Merge the form body
        // over the query string so both methods share this read-only handler.
        var values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, bodyReadError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(bodyReadError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    [bodyReadError ?? "Invalid request body."]);
            }

            foreach (var pair in bodyValues)
            {
                values[pair.Key] = pair.Value;
            }
        }

        if (!TryValidateAllowedParameters(values, queryValidator, AllowedQueryParameters.QueryDomains, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = GetValueString(values, "f");
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "queryDomains",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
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

        if (!TryResolveRequestedServiceLayersV2(new(service, snapshot, context, values), out var selectedLayers, out _, out var selectionError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [selectionError ?? "Invalid layer selection."]);
        }

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            selectedLayers.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(selectedLayers.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        // A masked field's domain names the field and lists its coded values, so it is left out as a hidden field's is.
        var domainList = new List<DomainInfo>();
        foreach (var pair in FilterAccessibleLayersV2(access, snapshot, selectedLayers))
        {
            var schemaResource = await HideMaskedFieldsAsync(context, pair.Resource, cancellationToken).ConfigureAwait(false);
            domainList.AddRange(schemaResource.SchemaFields
                .Where(static field => !field.Hidden && field.Domain is not null)
                .Select(field => MapDomainInfoV2(pair.Publication, pair.Resource, field, snapshot)));
        }

        var domains = domainList.ToArray();

        var response = new QueryDomainsResponse
        {
            Domains = domains
        };

        scope.SetSuccess(domains.Length);
        return Results.Json(response, FeatureServerJsonContext.Default.QueryDomainsResponse, contentType: "application/json");
    }

    private static DomainInfo MapDomainInfoV2(
        MetadataV2Layer publication,
        MetadataV2Object resource,
        MetadataV2Field field,
        MetadataV2GraphSnapshot snapshot)
    {
        var domain = field.Domain!;
        var layerId = publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1;

        return new DomainInfo
        {
            Type = domain.Type,
            Name = domain.Name,
            FieldName = field.Name,
            FieldType = GeoServicesFieldConventions.MapFieldType(field.Type),
            LayerId = layerId,
            CodedValues = domain.CodedValues.Count == 0
                ? null
                : domain.CodedValues
                    .Select(static codedValue => new DomainCodedValueInfo
                    {
                        Name = codedValue.Name,
                        Code = codedValue.Code.Clone()
                    })
                    .ToArray(),
            Range = domain.Range is null
                ? null
                : domain.Range
                    .Select(static value => (object)value.Clone())
                    .ToArray(),
            MergePolicy = domain.MergePolicy,
            SplitPolicy = domain.SplitPolicy
        };
    }

    private static async Task<IResult> HandleQueryRelationships(
        string serviceId,
        HttpContext context,
        [FromServices] ICommonQueryValidator queryValidator)
    {
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.Relationships, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "relationships",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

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

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            allPairs.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(allPairs.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        var accessibleLayers = await HideMaskedFieldsAsync(
            context, FilterAccessibleLayersV2(access, snapshot, allPairs), cancellationToken).ConfigureAwait(false);

        var response = new QueryRelationshipsResponse
        {
            Relationships = BuildServiceRelationshipResponseV2(accessibleLayers, snapshot)
        };

        scope.SetSuccess(response.Relationships?.Length ?? 0);
        return Results.Json(response, FeatureServerJsonContext.Default.QueryRelationshipsResponse, contentType: "application/json");
    }
}
