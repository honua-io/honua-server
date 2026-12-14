// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData.Services;

internal sealed record ODataPagingParameters(
    int? Top,
    int? Skip,
    bool? Count,
    PaginationValues Pagination,
    bool UseSkipToken)
{
    public long? AfterObjectId { get; init; }
}

internal static class ODataRequestValidation
{
    public static IResult? ValidateAllowedParameters(
        HttpContext context,
        ODataValidationService validationService,
        IReadOnlySet<string> allowedParameters)
    {
        var validationResult = validationService.ValidateAllowedParameters(context.Request.Query.Keys.ToArray(), allowedParameters);
        var error = QueryParameterValidationHelpers.GetValidationError(validationResult);
        if (error != null)
        {
            return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", error);
        }

        var format = GetQueryValue(context.Request.Query, "$format");
        if (ODataUtilityService.TryGetUnsupportedMetadataLevel(context.Request, format, out var metadataLevel))
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InvalidQueryOption",
                $"Unsupported metadata level '{metadataLevel}'. Supported values are 'minimal' and 'none'.");
        }

        return null;
    }

    // Layers declare the Features navigation for Layers({id})/Features, but the navigation is not
    // expandable: inlining every layer's features would be an unbounded read.
    public static IResult? RefuseLayerExpand(HttpContext context)
    {
        var expand = GetQueryValue(context.Request.Query, "$expand");
        if (expand is null)
        {
            return null;
        }

        var navigation = expand.Split('(', 2)[0].Trim();
        var message = navigation.Equals("Features", StringComparison.Ordinal)
            ? "$expand=Features is not supported on Layers. Read a layer's features from Layers({id})/Features."
            : $"Unknown navigation property '{navigation}' in $expand. Layers has one navigation, Features, and it is not expandable.";
        return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", message);
    }

    internal static string? GetQueryValue(IQueryCollection query, string key)
    {
        if (query.TryGetValue(key, out var values))
        {
            return values.ToString();
        }

        if (key.Length > 1 && key[0] == '$' && query.TryGetValue(key[1..], out values))
        {
            return values.ToString();
        }

        return null;
    }

    // $apply results have no server-driven continuation, so a $top above the page size is refused
    // rather than silently truncated.
    public static IResult? RefuseApplyTopAbovePageSize(HttpContext context, ODataValidationService validationService, int? top)
    {
        var maxPageSize = validationService.MaxPageSize;
        return top > maxPageSize
            ? ODataUtilityService.CreateODataError(
                context,
                "InvalidQueryOption",
                $"$top={top} exceeds the maximum page size of {maxPageSize} for $apply results. Request at most {maxPageSize} rows and page with $skip.")
            : null;
    }

    public static IResult? ValidateFormat(
        HttpContext context,
        ODataValidationService validationService,
        string? format)
    {
        var validation = validationService.ValidateFormat(format, ODataUtilityService.GetAllowedFormats());
        if (!validation.IsValid)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "InvalidQueryOption",
                validation.ErrorMessage ?? "Invalid format parameter.");
        }

        return null;
    }

    public static bool TryParsePaging(
        HttpContext context,
        ODataValidationService validationService,
        string? top,
        string? skip,
        string? skiptoken,
        string? count,
        out ODataPagingParameters? paging,
        out IResult? error)
    {
        return TryParsePaging(context, validationService, top, skip, skiptoken, count, filter: null, orderby: null, out paging, out error);
    }

    public static bool TryParsePaging(
        HttpContext context,
        ODataValidationService validationService,
        string? top,
        string? skip,
        string? skiptoken,
        string? count,
        string? filter,
        string? orderby,
        out ODataPagingParameters? paging,
        out IResult? error)
    {
        paging = null;
        error = null;

        if (!ODataParsingUtilities.TryParseOptionalInt(top, "$top", out var topValue, out var parseError))
        {
            error = ODataUtilityService.CreateODataError(context, "InvalidQueryOption", parseError!);
            return false;
        }

        if (!ODataParsingUtilities.TryParseOptionalInt(skip, "$skip", out var skipValue, out parseError))
        {
            error = ODataUtilityService.CreateODataError(context, "InvalidQueryOption", parseError!);
            return false;
        }

        // Decode opaque $skiptoken: a keyset cursor, a Base64Url-encoded offset or a legacy integer.
        int? skipTokenValue = null;
        long? afterObjectId = null;
        if (!string.IsNullOrWhiteSpace(skiptoken))
        {
            (skipTokenValue, afterObjectId, error) = DecodeSkipToken(context, (skiptoken, filter, orderby));
            if (error is not null)
            {
                return false;
            }
        }

        if (skipValue.HasValue && (skipTokenValue.HasValue || afterObjectId.HasValue))
        {
            error = ODataUtilityService.CreateODataError(
                context,
                "InvalidQueryOption",
                "$skip and $skiptoken cannot be used together.");
            return false;
        }

        if (!ODataParsingUtilities.TryParseOptionalBool(count, "$count", out var countValue, out parseError))
        {
            error = ODataUtilityService.CreateODataError(context, "InvalidQueryOption", parseError!);
            return false;
        }

        var resolvedSkip = skipTokenValue ?? skipValue;
        var paginationResult = validationService.ValidateAndNormalizePagination(resolvedSkip, topValue);
        if (!paginationResult.IsValid)
        {
            error = ODataUtilityService.CreateODataError(
                context,
                "InvalidQueryOption",
                paginationResult.ErrorMessage ?? "Invalid OData query.");
            return false;
        }

        paging = new ODataPagingParameters(
            topValue,
            resolvedSkip,
            afterObjectId.HasValue ? null : countValue,
            paginationResult.Value!,
            (skipTokenValue.HasValue || afterObjectId.HasValue) && !skipValue.HasValue)
        {
            AfterObjectId = afterObjectId
        };
        return true;
    }

    private static (int? SkipTokenValue, long? AfterObjectId, IResult? Error) DecodeSkipToken(
        HttpContext context,
        (string SkipToken, string? Filter, string? OrderBy) query)
    {
        var discriminator = ResolveSkipTokenDiscriminator(context);
        var bbox = context.Request.Query["bbox"].ToString();
        if (ODataSkipTokenService.IsKeysetToken(query.SkipToken))
        {
            var afterObjectId = string.IsNullOrWhiteSpace(query.OrderBy)
                ? ODataSkipTokenService.DecodeKeyset(query.SkipToken, new ODataSkipTokenScope(query.Filter, discriminator, bbox))
                : null;
            return afterObjectId.HasValue
                ? (null, afterObjectId, null)
                : (null, null, ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "$skiptoken is not valid for this request. The token may have been generated for a different filter, orderby clause, bbox, tenant, or principal."));
        }

        return ODataSkipTokenService.TryDecode(
            query.SkipToken, query.Filter, query.OrderBy, discriminator, out var decodedOffset, out var tokenError, bbox)
            ? (decodedOffset, null, null)
            : (null, null, ODataUtilityService.CreateODataError(context, "InvalidQueryOption", tokenError!));
    }

    public static IResult? TryGetPagingValues(
        HttpContext context,
        ODataValidationService validationService,
        string? top,
        string? skip,
        string? skiptoken,
        string? count,
        out PaginationValues pagination,
        out int? topValue,
        out int? skipValue,
        out bool? countValue,
        out bool useSkipToken)
    {
        return TryGetPagingValues(
            context, validationService, top, skip, skiptoken, count,
            filter: null, orderby: null,
            out pagination, out topValue, out skipValue, out countValue, out useSkipToken);
    }

    public static IResult? TryGetPagingValues(
        HttpContext context,
        ODataValidationService validationService,
        string? top,
        string? skip,
        string? skiptoken,
        string? count,
        string? filter,
        string? orderby,
        out PaginationValues pagination,
        out int? topValue,
        out int? skipValue,
        out bool? countValue,
        out bool useSkipToken)
    {
        if (!TryParsePaging(context, validationService, top, skip, skiptoken, count, filter, orderby, out var paging, out var error))
        {
            pagination = new PaginationValues(0, 0);
            topValue = null;
            skipValue = null;
            countValue = null;
            useSkipToken = false;
            return error;
        }

        pagination = paging!.Pagination;
        topValue = paging.Top;
        skipValue = paging.Skip;
        countValue = paging.Count;
        useSkipToken = paging.UseSkipToken;
        return null;
    }

    internal static string ResolveSkipTokenDiscriminator(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var subject = ResolveSubject(context.User);
        return $"tenant:{tenantId ?? "<none>"}|subject:{subject}";
    }

    private static string ResolveSubject(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return "<anonymous>";
        }

        var apiKeyId = principal.FindFirst("api_key_id")?.Value;
        if (!string.IsNullOrWhiteSpace(apiKeyId))
        {
            return $"api-key:{apiKeyId}";
        }

        var userId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("sub")?.Value
            ?? principal.Identity?.Name;

        return string.IsNullOrWhiteSpace(userId) ? "<authenticated>" : $"user:{userId}";
    }
}
