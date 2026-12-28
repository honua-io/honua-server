// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed class FeatureQueryValidator
{
    private readonly ICommonQueryValidator _commonQueryValidator;

    // GSR silently caps an over-maximum resultRecordCount to maxRecordCount and
    // returns the capped page with exceededTransferLimit:true rather than rejecting the
    // request with a 400. Clients commonly pass a large "give me
    // everything" resultRecordCount, so clamp to the limit instead of failing. The
    // executor still detects the overflow (it probes one extra row) and emits
    // exceededTransferLimit:true, so the response stays spec-correct.
    private static readonly PaginationValidationOptions _featureQueryPagination =
        new(MinOffset: 0, MinLimit: 0, OffsetParameterName: "resultOffset", LimitParameterName: "resultRecordCount")
        {
            ClampLimitToMaximum = true
        };

    // queryRelatedRecords keeps the stricter contract: an over-maximum resultRecordCount
    // is rejected with a 400 ("Query parameters exceed configured limits") rather than
    // silently clamped. The clamp above is intentionally scoped to the primary feature
    // query operation. An omitted resultRecordCount stays null here
    // so the related-records query can use maxRecordCount and exceededTransferLimit
    // instead of the default page size.
    private static readonly PaginationValidationOptions _relatedRecordsPagination =
        new(MinOffset: 0, MinLimit: 1, OffsetParameterName: "resultOffset", LimitParameterName: "resultRecordCount");

    public FeatureQueryValidator(ICommonQueryValidator commonQueryValidator)
    {
        _commonQueryValidator = commonQueryValidator ?? throw new ArgumentNullException(nameof(commonQueryValidator));
    }

    public QueryValidationResult ValidateQueryLimits(QueryParameters queryParams)
    {
        if (queryParams.ReturnIdsOnly && queryParams.ResultRecordCount is < 0)
        {
            return QueryValidationResult.Invalid("resultRecordCount must be 0 or greater.");
        }

        var effectiveResultRecordCount = queryParams.ReturnIdsOnly
            ? null
            : queryParams.ResultRecordCount;
        if (!queryParams.ReturnIdsOnly && !effectiveResultRecordCount.HasValue)
        {
            if (queryParams.ObjectIds is { Length: > 0 })
            {
                // ObjectIds queries should not be truncated by the default record-count limit.
                effectiveResultRecordCount = queryParams.ObjectIds.Length;
            }
            else if (queryParams.ResultOffset.HasValue)
            {
                // GeoServices REST: when resultOffset is provided without resultRecordCount,
                // return up to maxRecordCount features.
                effectiveResultRecordCount = _commonQueryValidator.QueryLimits.MaxRecordCount;
            }
        }

        var paginationResult = _commonQueryValidator.ValidateAndNormalizePagination(
            queryParams.ResultOffset,
            effectiveResultRecordCount,
            _featureQueryPagination);
        if (!paginationResult.IsValid)
        {
            return QueryValidationResult.Invalid(paginationResult.ErrorMessage ?? "Invalid pagination parameters.");
        }

        var pagination = paginationResult.Value!;

        var validatedParams = queryParams with
        {
            ResultOffset = queryParams.ReturnIdsOnly
                ? (queryParams.ResultOffset.HasValue ? pagination.Offset : null)
                : pagination.Offset,
            ResultRecordCount = queryParams.ReturnIdsOnly ? queryParams.ResultRecordCount : pagination.Limit
        };

        return QueryValidationResult.Valid(validatedParams);
    }

    public RelatedRecordsValidationResult ValidateRelatedRecordsLimits(QueryRelatedRecordsParameters queryParams)
    {
        var paginationResult = _commonQueryValidator.ValidateAndNormalizePagination(
            queryParams.ResultOffset,
            queryParams.ResultRecordCount,
            _relatedRecordsPagination);
        if (!paginationResult.IsValid)
        {
            return RelatedRecordsValidationResult.Invalid(paginationResult.ErrorMessage ?? "Invalid record count.");
        }

        var pagination = paginationResult.Value!;

        // Create new validated parameters object
        var validatedParams = new QueryRelatedRecordsParameters
        {
            ObjectIds = queryParams.ObjectIds,
            GlobalIds = queryParams.GlobalIds,
            RelationshipId = queryParams.RelationshipId,
            OutFields = queryParams.OutFields,
            ReturnGeometry = queryParams.ReturnGeometry,
            F = queryParams.F,
            OutSr = queryParams.OutSr,
            ReturnZ = queryParams.ReturnZ,
            ReturnM = queryParams.ReturnM,
            GeometryPrecision = queryParams.GeometryPrecision,
            MaxAllowableOffset = queryParams.MaxAllowableOffset,
            GdbVersion = queryParams.GdbVersion,
            SqlFormat = queryParams.SqlFormat,
            HistoricMoment = queryParams.HistoricMoment,
            ReturnTrueCurves = queryParams.ReturnTrueCurves,
            ResultOffset = queryParams.ReturnCountOnly ? null : pagination.Offset,
            // Null stays null. ValidateAndNormalizePagination substitutes DefaultRecordCount
            // when the caller omits a limit; copying that into related records truncates the
            // whole relationship at one global page and hides the rest.
            ResultRecordCount = queryParams.ReturnCountOnly || !queryParams.ResultRecordCount.HasValue
                ? null
                : pagination.Limit,
            Where = queryParams.Where,
            OrderByFields = queryParams.OrderByFields,
            ReturnCountOnly = queryParams.ReturnCountOnly
        };

        return RelatedRecordsValidationResult.Valid(validatedParams);
    }
}
