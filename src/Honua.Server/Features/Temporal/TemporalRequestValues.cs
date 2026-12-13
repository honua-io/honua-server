// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Numerics;
using Honua.Core.Features.Temporal.Domain;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Temporal;

// A temporal request value as read: the value, or the 400 problem naming why it is not valid.
internal readonly record struct ParsedRequestValue<T>(T Value, IResult? Problem);

// The as-of read's query values, as the client sent them.
internal sealed record TemporalAsOfQuery(string? Generation, string? Timestamp, string? Limit);

// Whole-number and date-time values of the temporal API: a malformed value is a 400 problem naming the value.
internal static class TemporalRequestValues
{
    public static ParsedRequestValue<TemporalAsOfRequest?> AsOfRequest(HttpContext context, TemporalAsOfQuery query)
    {
        var generation = WholeNumber<long>(context, query.Generation, "Query parameter 'generation'");
        var limit = WholeNumber<int>(context, query.Limit, "Query parameter 'limit'");
        var timestamp = Timestamp(context, query.Timestamp);
        var problem = generation.Problem ?? limit.Problem ?? timestamp.Problem;
        return problem is null
            ? new(new TemporalAsOfRequest(generation.Value, timestamp.Value, limit.Value), null)
            : new(null, problem);
    }

    public static ParsedRequestValue<TemporalTimelineRequest?> TimelineRequest(HttpContext context, string featureId)
    {
        var feature = WholeNumber<long>(context, featureId, "Route value 'featureId'");
        var limit = QueryLimit(context);
        var problem = feature.Problem ?? limit.Problem;
        return problem is null && feature.Value is { } id
            ? new(new TemporalTimelineRequest(id, limit.Value, context.Request.Query["cursor"].FirstOrDefault()), null)
            : new(null, problem ?? Malformed(context, "Route value 'featureId'"));
    }

    public static ParsedRequestValue<int?> QueryLimit(HttpContext context)
        => WholeNumber<int>(context, context.Request.Query["limit"].FirstOrDefault(), "Query parameter 'limit'");

    // An empty value is absent, as the framework's nullable binding treats it.
    private static ParsedRequestValue<T?> WholeNumber<T>(HttpContext context, string? raw, string value)
        where T : struct, INumberBase<T>
    {
        if (string.IsNullOrEmpty(raw))
        {
            return default;
        }

        return T.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? new(parsed, null)
            : new(null, Malformed(context, value));
    }

    private static ParsedRequestValue<DateTimeOffset?> Timestamp(HttpContext context, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return default;
        }

        const DateTimeStyles Utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, Utc, out var parsed)
            ? new(parsed, null)
            : new(null, BadRequest(context, "Query parameter 'timestamp' must be a valid ISO-8601 date-time."));
    }

    private static IResult Malformed(HttpContext context, string value) => BadRequest(context, $"{value} must be a whole number.");

    private static IResult BadRequest(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail);
}
