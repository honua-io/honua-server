// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Protocols.OData;

internal sealed partial class ODataAdvancedQueryHandler(
    ODataQuerySearchService querySearchService,
    ODataValidationService validationService,
    ILogger<ODataAdvancedQueryHandler> logger)
{
    private readonly ODataQuerySearchService _querySearchService = querySearchService ?? throw new ArgumentNullException(nameof(querySearchService));
    private readonly ODataValidationService _validationService = validationService ?? throw new ArgumentNullException(nameof(validationService));
    private readonly ILogger<ODataAdvancedQueryHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<IResult> HandleApplyAsync(
        HttpContext context,
        int layerId,
        [FromQuery(Name = "$apply")] string? apply = null,
        [FromQuery(Name = "$filter")] string? filter = null,
        [FromQuery(Name = "$format")] string? format = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureQuery,
            ActivityKind.Internal);
        try
        {
            activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
            activity?.SetTag(HonuaTelemetry.Tags.Operation, "apply");
            activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(System.Globalization.CultureInfo.InvariantCulture));

            ODataLog.ApplyRequested(_logger, layerId);

            var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
                context,
                _validationService,
                AllowedQueryParameters.Apply);
            if (queryValidation != null)
            {
                return queryValidation;
            }

            if (string.IsNullOrWhiteSpace(apply))
            {
                return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", "$apply parameter is required.");
            }

            var formatValidation = ODataRequestValidation.ValidateFormat(context, _validationService, format);
            if (formatValidation != null)
            {
                return formatValidation;
            }

            var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);
            var layerValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
                context,
                layerId,
                LayerValidationHelpers.ValidationProtocol.OData,
                requiredProtocol: ODataProtocolConstants.ProtocolName,
                cancellationToken: effectiveToken);
            if (!layerValidation.IsValid)
            {
                return layerValidation.ErrorResult!;
            }
            var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);

            var result = await _querySearchService.HandleApplyAsync(
                new(layerId, apply, null, baseUrl, context)
                {
                    ResultOptions = new ODataApplyResultOptions(null, new ODataResultPage(null, null), ODataResultCount.Omitted)
                    {
                        Filter = filter
                    }
                },
                effectiveToken);
            if (!ODataUtilityService.ShouldIncludeContext(context.Request, format))
            {
                result = new ODataAggregationResult
                {
                    Context = null,
                    Value = result.Value
                };
            }

            ODataUtilityService.SetODataHeaders(context);
            HonuaTelemetry.SetSuccess(activity, result.Value.Length);
            return Results.Json(result, ODataJsonContext.Default.ODataAggregationResult,
                contentType: ODataUtilityService.GetODataContentType(context.Request, format));
        }
        catch (OperationCanceledException)
            when (ODataUtilityService.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.InvalidApplyExpression(_logger, layerId, ex);
            return ODataUtilityService.CreateODataError(context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden);
        }
        catch (Honua.Core.Exceptions.ResourceConflictException ex)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.InvalidApplyExpression(_logger, layerId, ex);
            return ODataUtilityService.CreateODataError(context, "AmbiguousIdentifier", ex.Message, 409);
        }
        catch (Honua.Core.Exceptions.ResourceNotFoundException ex)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.InvalidApplyExpression(_logger, layerId, ex);
            var safeDetail = ExceptionMapper.Map(ex).Detail;
            return ODataUtilityService.CreateODataError(context, "ResourceNotFound", safeDetail, 404);
        }
        catch (Exception ex) when (ODataUtilityService.IsInvalidQueryException(ex))
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.InvalidApplyExpression(_logger, layerId, ex);
            var safeDetail = ExceptionMapper.Map(ex).Detail;
            return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", safeDetail);
        }
        // Intentional broad catch: this is the request-handling boundary for $apply; the
        // exception is logged (Log.ApplyFailed) and mapped to an OData-format 500 error.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.ApplyFailed(_logger, layerId, ex);
            return ODataUtilityService.CreateODataFailure(context, ex, "An error occurred processing the aggregation request");
        }
    }

    public async Task<IResult> HandleSearchAsync(
        HttpContext context,
        int layerId,
        [FromQuery(Name = "$search")] string? search = null,
        [FromQuery(Name = "$filter")] string? filter = null,
        [FromQuery(Name = "$orderby")] string? orderby = null,
        [FromQuery(Name = "$select")] string? select = null,
        [FromQuery(Name = "$expand")] string? expand = null,
        [FromQuery(Name = "$top")] string? top = null,
        [FromQuery(Name = "$skip")] string? skip = null,
        [FromQuery(Name = "$count")] string? count = null,
        [FromQuery(Name = "$format")] string? format = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureQuery,
            ActivityKind.Internal);
        try
        {
            activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
            activity?.SetTag(HonuaTelemetry.Tags.Operation, "search");
            activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(System.Globalization.CultureInfo.InvariantCulture));

            ODataLog.SearchRequested(_logger, layerId);

            var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
                context,
                _validationService,
                AllowedQueryParameters.Search);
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

            if (ODataParsingUtilities.HasEmptyCommaSeparatedToken(expand))
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "$expand contains an empty navigation expression.");
            }

            if (string.IsNullOrWhiteSpace(search))
            {
                return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", "$search parameter is required.");
            }

            var formatValidation = ODataRequestValidation.ValidateFormat(context, _validationService, format);
            if (formatValidation != null)
            {
                return formatValidation;
            }

            var pagingError = ODataRequestValidation.TryGetPagingValues(
                context,
                _validationService,
                top,
                skip,
                skiptoken: null,
                count,
                out var pagination,
                out var topValue,
                out _,
                out var countValue,
                out _);
            if (pagingError != null)
            {
                return pagingError;
            }

            var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);
            var layerValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
                context,
                layerId,
                LayerValidationHelpers.ValidationProtocol.OData,
                requiredProtocol: ODataProtocolConstants.ProtocolName,
                cancellationToken: effectiveToken);
            if (!layerValidation.IsValid)
            {
                return layerValidation.ErrorResult!;
            }
            var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);

            var result = await _querySearchService.HandleSearchAsync(
                layerId,
                search,
                baseUrl,
                topValue,
                pagination.Offset,
                countValue,
                filter,
                orderby,
                select,
                expand,
                context,
                cancellationToken: effectiveToken);
            if (!ODataUtilityService.ShouldIncludeContext(context.Request, format))
            {
                result = new ODataSearchResult
                {
                    Context = null,
                    Count = result.Count,
                    Value = result.Value,
                    NextLink = result.NextLink
                };
            }

            ODataCrsUtilities.SetFeatureResponseHeaders(context, layerValidation.Resource!.ReadSrid() ?? 4326);
            HonuaTelemetry.SetSuccess(activity, result.Value.Length);
            return Results.Json(result, ODataJsonContext.Default.ODataSearchResult,
                contentType: ODataUtilityService.GetODataContentType(context.Request, format));
        }
        catch (OperationCanceledException)
            when (ODataUtilityService.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.SearchFailed(_logger, layerId, ex);
            return ODataUtilityService.CreateODataError(context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden);
        }
        catch (Honua.Core.Exceptions.ResourceConflictException ex)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.SearchFailed(_logger, layerId, ex);
            return ODataUtilityService.CreateODataError(context, "AmbiguousIdentifier", ex.Message, 409);
        }
        catch (Honua.Core.Exceptions.ResourceNotFoundException ex)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.SearchFailed(_logger, layerId, ex);
            var safeDetail = ExceptionMapper.Map(ex).Detail;
            return ODataUtilityService.CreateODataError(context, "ResourceNotFound", safeDetail, 404);
        }
        catch (Exception ex) when (ODataUtilityService.IsInvalidQueryException(ex))
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.SearchFailed(_logger, layerId, ex);
            var safeDetail = ExceptionMapper.Map(ex).Detail;
            return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", safeDetail);
        }
        // Intentional broad catch: this is the request-handling boundary for $search; the
        // exception is logged (Log.SearchFailed) and mapped to an OData-format 500 error.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HonuaTelemetry.RecordException(activity, ex);
            Log.SearchFailed(_logger, layerId, ex);
            return ODataUtilityService.CreateODataFailure(context, ex, "An error occurred processing the search request");
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 3017, Level = LogLevel.Warning, Message = "Invalid OData $apply expression for layer {LayerId}.")]
        public static partial void InvalidApplyExpression(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3018, Level = LogLevel.Error, Message = "OData $apply aggregation failed for layer {LayerId}.")]
        public static partial void ApplyFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3019, Level = LogLevel.Error, Message = "OData $search failed for layer {LayerId}.")]
        public static partial void SearchFailed(ILogger logger, int layerId, Exception exception);
    }
}
