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
    private static async Task<IResult> HandleValidateSql(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.validateSQL");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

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
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // validateSQL is GET or POST. Merge query and (for POST) form/body values so the
        // GSR parameters can arrive via either transport.
        IReadOnlyDictionary<string, StringValues> values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
            }

            var mergedValues = ToCaseInsensitiveDictionary(context.Request.Query);
            foreach (var pair in bodyValues)
            {
                mergedValues[pair.Key] = pair.Value;
            }

            values = mergedValues;
        }

        // the GSR validateSQL uses the `sql` parameter. We tolerate the legacy `where` alias
        // for backward compatibility.
        var sqlExpression = GetValueString(values, "sql");
        if (string.IsNullOrWhiteSpace(sqlExpression))
        {
            sqlExpression = GetValueString(values, "where");
        }

        if (string.IsNullOrWhiteSpace(sqlExpression))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "sql parameter is required");
        }

        // sqlType is optional and overloaded across two distinct GSR concepts:
        //   * a SQL-dialect selector (standard|native) or omitted, validated as a where clause;
        //   * the canonical validateSQL clause-type enum the real GSR clients send
        //     (esriSQLTypeWhere/OrderBy/Expression) plus its short forms (where/orderBy/
        //     expression) and the GSR API for Python's `statement` alias.
        var sqlType = GetValueString(values, "sqlType");
        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();

        var clauseType = "where";
        if (!string.IsNullOrWhiteSpace(sqlType) && !IsSqlDialectType(sqlType))
        {
            clauseType = NormalizeServiceSqlType(sqlType);
            if (!IsSupportedServiceSqlType(clauseType))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid sqlType parameter",
                    ["sqlType must be a SQL dialect ('standard'/'native') or a clause type ('where'/'orderBy'/'expression', or the canonical 'esriSQLType*' enum)."]);
            }
        }

        var (isValid, validationError) = ValidateServiceSql(
            filterService,
            sqlExpression,
            clauseType,
            await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false));
        var response = new ValidateSqlResponse
        {
            IsValidSql = isValid,
            ValidationError = isValid ? null : validationError
        };
        return Results.Json(response, FeatureServerJsonContext.Default.ValidateSqlResponse, contentType: "application/json");
    }

    private static bool IsSqlDialectType(string sqlType)
        => string.Equals(sqlType, "standard", StringComparison.OrdinalIgnoreCase)
           || string.Equals(sqlType, "native", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> HandleServiceValidateSql(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.validateSQL.service");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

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

        var queryValues = ToCaseInsensitiveDictionary(context.Request.Query);
        if (!TryResolveRequestedServiceLayersV2(new(service, snapshot, context, queryValues), out var selectedLayers, out _, out var selectionError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [selectionError ?? "Invalid layer selection."]);
        }

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            selectedLayers.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Query,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(selectedLayers.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        var accessibleLayers = FilterAccessibleLayersV2(access, snapshot, selectedLayers);
        if (accessibleLayers.Length == 0)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Service '{service.EffectivePublicName}' has no accessible layers to validate SQL against.");
        }

        // validateSQL is GET or POST. Merge query and (for POST) form/body values so the
        // GSR parameters can arrive via either transport.
        IReadOnlyDictionary<string, StringValues> values = queryValues;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
            }

            var mergedValues = ToCaseInsensitiveDictionary(context.Request.Query);
            foreach (var pair in bodyValues)
            {
                mergedValues[pair.Key] = pair.Value;
            }

            values = mergedValues;
        }

        var sqlExpression = GetValueString(values, "sql");
        if (string.IsNullOrWhiteSpace(sqlExpression))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "sql parameter is required");
        }

        // the GSR service-level sqlType is one of where|orderBy|expression. It defaults to
        // `where` when omitted, matching the most common GSR client usage. Real GSR
        // clients send the canonical enum (esriSQLTypeWhere/OrderBy/Expression), so map those
        // to the short forms while still accepting the short forms directly.
        var sqlType = GetValueString(values, "sqlType");
        sqlType = string.IsNullOrWhiteSpace(sqlType) ? "where" : NormalizeServiceSqlType(sqlType);

        if (!IsSupportedServiceSqlType(sqlType))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid sqlType parameter",
                ["sqlType must be 'where', 'orderBy', or 'expression'."]);
        }

        // Validate against a representative accessible layer of the service.
        var representativeResource = await HideMaskedFieldsAsync(
            context, accessibleLayers[0].Resource, cancellationToken).ConfigureAwait(false);
        var (isValid, validationError) = ValidateServiceSql(
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            sqlExpression,
            sqlType,
            representativeResource);

        var response = new ValidateSqlResponse
        {
            IsValidSql = isValid,
            ValidationError = isValid ? null : validationError
        };
        return Results.Json(response, FeatureServerJsonContext.Default.ValidateSqlResponse, contentType: "application/json");
    }

    private static bool IsSupportedServiceSqlType(string sqlType)
        => string.Equals(sqlType, "where", StringComparison.OrdinalIgnoreCase)
           || string.Equals(sqlType, "orderBy", StringComparison.OrdinalIgnoreCase)
           || string.Equals(sqlType, "expression", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeServiceSqlType(string sqlType)
    {
        if (string.Equals(sqlType, "esriSQLTypeWhere", StringComparison.OrdinalIgnoreCase))
        {
            return "where";
        }

        if (string.Equals(sqlType, "esriSQLTypeOrderBy", StringComparison.OrdinalIgnoreCase))
        {
            return "orderBy";
        }

        if (string.Equals(sqlType, "esriSQLTypeExpression", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sqlType, "statement", StringComparison.OrdinalIgnoreCase))
        {
            return "expression";
        }

        return sqlType;
    }

    private static (bool IsValid, string? Error) ValidateServiceSql(
        IFilterExpressionService filterService,
        string sqlExpression,
        string sqlType,
        MetadataV2Object resource)
    {
        if (string.Equals(sqlType, "orderBy", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                CallerOrderByFields.ParseCallerOrderBy(sqlExpression, resource);
                return (true, null);
            }
            catch (InvalidOperationException ex)
            {
                return (false, ex.Message);
            }
        }

        // where + expression both validate as GSR SQL filter expressions, but only a where has to be a condition. Parse for
        // syntax, then translate against the layer schema so unknown fields / type
        // mismatches are reported as invalid rather than passing a syntactic-only check.
        var parseResult = string.Equals(sqlType, "where", StringComparison.OrdinalIgnoreCase)
            ? GeoServicesWhereClause.Parse(filterService, resource, sqlExpression)
            : filterService.Parse(FilterLanguage.GeoServicesSql, sqlExpression);
        if (!parseResult.IsSuccess)
        {
            return (false, parseResult.ErrorMessage ?? "Invalid SQL syntax.");
        }

        if (parseResult.Expression != null)
        {
            // A hidden field validates like an undeclared one, so validateSQL is no existence probe.
            var translationResult = filterService.Translate(parseResult.Expression, resource.WithoutHiddenSchemaFields());
            if (!translationResult.IsSuccess)
            {
                return (false, translationResult.ErrorMessage ?? "Invalid SQL expression for the service schema.");
            }
        }

        return (true, null);
    }

    private static (GeoServicesFeature[]? Features, IResult? Error) TryParseEditsArray(
        IReadOnlyDictionary<string, Microsoft.Extensions.Primitives.StringValues> values,
        HttpContext context)
    {
        var edits = GetValueString(values, "edits");
        if (string.IsNullOrWhiteSpace(edits))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "edits parameter is required"));
        }

        GeoServicesFeature[]? features;
        try
        {
            features = JsonSerializer.Deserialize(edits, FeatureServerJsonContext.Default.GeoServicesFeatureArray);
        }
        catch (JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid edits parameter",
                ["edits must be a valid JSON array of features."]));
        }

        return (features, null);
    }
}
