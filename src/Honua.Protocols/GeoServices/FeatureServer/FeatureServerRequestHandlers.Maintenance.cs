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
    private static async Task<IResult> HandleCalculate(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.calculate");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        if (!ApplyEditsIdempotency.TryResolveKey(context, out var calculateIdempotencyKey, out var calculateIdempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, calculateIdempotencyError!);
        }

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
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Update, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // Per-operation authorization (BH3-001/BH3-014): calculate is a bulk field update.
        var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            resource,
            service,
            AuthorizationOperation.Update,
            cancellationToken);
        if (rbacError != null)
        {
            return rbacError;
        }

        // Calculate is a bulk field update; enforce the same Pro FeatureServer-editing
        // entitlement as every other FeatureServer write entrypoint before doing
        // any read work (the shared edits handler re-checks it per batch below).
        var licenseError = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.FeatureServerEditsKey, "FeatureServer editing");
        if (licenseError != null)
        {
            return licenseError;
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = ResolveFeatureServerStorageLayerIdV2(snapshot, publication, resource);
        if (storageLayerId is null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
        }

        if (FeatureServerEditRefusals.ForSourceTable(context, snapshot, publication) is { } sourceTableRefusal)
        {
            return sourceTableRefusal;
        }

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

        var calculateIdempotency = new ApplyEditsIdempotencyChoice(
            calculateIdempotencyKey,
            calculateIdempotencyKey is null ? null : ApplyEditsRequestFingerprint.Of("calculate", values));

        var calcExpression = GetValueString(values, "calcExpression");
        if (string.IsNullOrWhiteSpace(calcExpression))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "calcExpression parameter is required");
        }

        // Parse calcExpression as JSON array of {field, sqlExpression} or {field, value}.
        if (!TryParseCalcExpressionEntries(calcExpression, out var expressions))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid calcExpression parameter",
                ["calcExpression must be a valid JSON array of {field, sqlExpression} or {field, value} objects."]);
        }

        if (expressions.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "calcExpression must contain at least one expression");
        }

        // Validate each expression
        var parsedExpressions = new List<(string Field, object? Value, bool HasValue, string? SqlExpression)>();
        foreach (var expr in expressions)
        {
            if (string.IsNullOrWhiteSpace(expr.Field))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Each calcExpression entry must have a 'field' property");
            }

            if (!expr.HasValue && string.IsNullOrWhiteSpace(expr.SqlExpression))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"calcExpression entry for field '{expr.Field}' must have a 'value' or 'sqlExpression' property");
            }

            if (expr.HasValue)
            {
                parsedExpressions.Add((expr.Field, expr.Value, true, null));
            }
            else if (!TryValidateCalcExpression(expr.SqlExpression!, out var parseError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Unsupported expression for field '{expr.Field}'",
                    [parseError ?? "Expression is not supported."]);
            }
            else
            {
                parsedExpressions.Add((expr.Field, null, false, expr.SqlExpression));
            }
        }

        // Hidden schema fields and request-scoped field masks are neither calculate inputs nor outputs, and are
        // reported as missing fields. The candidate read returns the full attribute bag, so a sqlExpression could
        // otherwise copy a publisher-hidden value into a visible field.
        var unavailableFields = resource.SchemaFields
            .Where(static field => field.Hidden)
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var maskSource = context.RequestServices.GetService<IFieldMaskSource>();
        if (maskSource is not null)
        {
            unavailableFields.UnionWith(await maskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false));
        }

        var availableFields = resource.SchemaFields
            .Select(static field => field.Name)
            .Where(name => !unavailableFields.Contains(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, _, _, sqlExpression) in parsedExpressions)
        {
            if (!availableFields.Contains(field))
            {
                return StandardErrorHelpers.CreateBadRequest(context, $"Field '{field}' does not exist in layer {layerId}.");
            }

            if (IsFeatureIdentifier(resource, field))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context, $"Field '{field}' identifies the feature and cannot be calculated.");
            }

            if (sqlExpression is null)
            {
                continue;
            }

            if (!TryInspectCalcExpression(sqlExpression, out var sourceFields, out var sourceError))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Unsupported expression for field '{field}'",
                    [sourceError ?? "Expression is not supported."]);
            }

            if (sourceFields.FirstOrDefault(sourceField => !availableFields.Contains(sourceField)) is { } missingSource)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context, $"Field '{missingSource}' does not exist in layer {layerId}.");
            }
        }

        // Resolve gdbVersion before any read: the candidate read must see the named
        // version's rows and the update batches must target that version, never DEFAULT.
        var gdbVersion = GetValueString(values, "gdbVersion");
        var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
            context, gdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError != null)
        {
            return versionError;
        }

        // Build optional WHERE filter
        var whereClause = GetValueString(values, "where");
        var versioned = versionContext is { IsDefault: false };
        var baseQuery = new FeatureQuery
        {
            VersionContext = versioned ? versionContext : null,
            IncludeReadStateToken = !versioned
        };
        var (query, whereError) = ApplyCalculateWhereFilter(
            context, resource.WithSchemaFieldsHidden(unavailableFields), (whereClause, baseQuery));
        if (whereError is not null)
        {
            return whereError;
        }

        var maxRecordCount = EffectiveLimits.For(context.RequestServices).Query.MaxRecordCount;
        // Query one row beyond the transfer limit so a truncated match set is
        // rejected up front instead of silently calculating only the first page.
        query = query with { Limit = maxRecordCount + 1 };

        // Query features to update via the routed feature reader so bound providers and
        // read security policies apply consistently with FeatureServer query/analytics paths.
        var featureReader = await ResolveAnalyticsFeatureReaderAsync(
            context, snapshot, service, resource, publication, storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var editsHandler = context.RequestServices.GetRequiredService<FeatureServerEditsHandler>();
        var editLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Edits;
        var batchSize = Math.Max(1, Math.Min(editLimits.MaxFeaturesPerEdit, editLimits.MaxEditsPerTransaction));

        IApplyEditsIdempotencyStore? idempotencyStore = null;
        ApplyEditsIdempotencyScope? heldReservation = null;
        string? heldReservationToken = null;
        if (calculateIdempotency.Key is not null)
        {
            if (IdempotencyCaller.Resolve(context) is not { } caller)
            {
                return StandardErrorHelpers.CreateBadRequest(context, IdempotencyCaller.UnbindableCallerMessage);
            }

            idempotencyStore = context.RequestServices.GetRequiredService<IApplyEditsIdempotencyStore>();
            var idempotencyScope = new ApplyEditsIdempotencyScope(
                serviceId,
                layerId,
                caller,
                new ApplyEditsRequestIdentity(calculateIdempotency.Key, calculateIdempotency.RequestFingerprint!));

            var replay = await idempotencyStore.TryGetCalculateAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (replay is not null && !replay.IsFor(idempotencyScope))
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ReusedKeyConflictMessage);
            }

            if (replay is { } recorded)
            {
                return Results.Json(
                    recorded.Response,
                    FeatureServerJsonContext.Default.CalculateResponse,
                    contentType: "application/json");
            }

            var reservationToken = await idempotencyStore.TryReserveAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (reservationToken is null)
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
            }

            heldReservation = idempotencyScope;
            heldReservationToken = reservationToken;
        }

        var claim = heldReservation is { } claimScope && heldReservationToken is { } claimToken
            ? idempotencyStore!.ClaimReceipt(claimScope, claimToken)
            : null;

        // Each update carries the state token of the row its expressions were evaluated on, so a
        // row that another writer changed, or that stopped matching the where clause, fails the
        // write. The candidates are then re-read and re-evaluated, a bounded number of times.
        var mayHaveCommitted = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                QueryResult<Feature> queryResult;
                try
                {
                    queryResult = await featureReader.QueryAsync(storageLayerId.Value, query, cancellationToken).ConfigureAwait(false);
                }
                catch (MaskedFieldReferenceException ex)
                {
                    return StandardErrorHelpers.CreateQueryFailure(context, ex, "Failed to query calculate candidates.");
                }

                if (queryResult.Items.Length == 0)
                {
                    var emptyCalcResponse = new CalculateResponse { Success = true, UpdatedFeatureCount = 0 };
                    if (idempotencyStore is not null && heldReservation is { } emptyScope && heldReservationToken is { } emptyToken)
                    {
                        mayHaveCommitted = true;
                        await idempotencyStore.SetCalculateAsync(emptyScope, emptyToken, emptyCalcResponse, CancellationToken.None).ConfigureAwait(false);
                    }

                    return Results.Json(emptyCalcResponse, FeatureServerJsonContext.Default.CalculateResponse, contentType: "application/json");
                }

                if (queryResult.Items.Length > maxRecordCount || queryResult.HasMoreResults)
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Too many features match the calculate filter",
                        [$"The where clause matches more than {maxRecordCount} features; narrow the filter and retry."]);
                }

                var built = BuildCalculateUpdates(queryResult.Items, new CalculateExpressionPlan(parsedExpressions, objectIdFieldName, versioned ? CalculateRowGuard.VersionManaged : CalculateRowGuard.StateToken));
                if (built.Error is { } expressionError)
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        $"Unsupported expression for field '{expressionError.Field}'",
                        [expressionError.Message]);
                }

                // Apply the expressions per feature and route the writes through the shared
                // FeatureServer edit pipeline (attribute validation, attribute rules, plugin
                // hooks, mutation events, and output-cache invalidation) instead of writing
                // directly through IFeatureWriter.
                mayHaveCommitted = true;
                var outcome = await ApplyCalculateBatchesAsync(
                    context,
                    editsHandler,
                    serviceId,
                    layerId,
                    built.Updates! with { Claim = claim },
                    gdbVersion,
                    editLimits,
                    batchSize,
                    versioned,
                    cancellationToken).ConfigureAwait(false);
                mayHaveCommitted = outcome.MayHaveCommitted;
                if (!outcome.Conflicted)
                {
                    if (outcome.CommittedResponse is { } committedResponse &&
                        idempotencyStore is not null &&
                        heldReservation is { } recordScope &&
                        heldReservationToken is { } recordToken)
                    {
                        await idempotencyStore.SetCalculateAsync(recordScope, recordToken, committedResponse, CancellationToken.None).ConfigureAwait(false);
                    }

                    return outcome.Result;
                }

                if (attempt >= CalculateMaxAttempts)
                {
                    return StandardErrorHelpers.CreateConflict(context,
                        "Features matching the calculate filter kept changing during the calculate. Retry the request.");
                }
            }
        }
        finally
        {
            if (idempotencyStore is not null &&
                heldReservation is { } releaseScope &&
                heldReservationToken is { } releaseToken &&
                !mayHaveCommitted)
            {
                await idempotencyStore.ReleaseAsync(releaseScope, releaseToken).ConfigureAwait(false);
            }
        }
    }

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
