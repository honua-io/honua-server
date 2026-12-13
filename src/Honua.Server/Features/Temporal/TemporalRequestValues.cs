// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Temporal;

// Whole-number request values of the temporal API: a malformed value is a 400 problem naming the value.
internal static class TemporalRequestValues
{
    public static bool TryReadQueryInt32(
        HttpContext context, string name, out int? value, [NotNullWhen(false)] out IResult? problem)
        => TryParseQueryInt32(context, name, context.Request.Query[name].FirstOrDefault(), out value, out problem);

    public static bool TryParseQueryInt32(
        HttpContext context, string name, string? raw, out int? value, [NotNullWhen(false)] out IResult? problem)
    {
        value = null;
        problem = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        problem = Malformed(context, $"Query parameter '{name}'");
        return false;
    }

    public static bool TryParseQueryInt64(
        HttpContext context, string name, string? raw, out long? value, [NotNullWhen(false)] out IResult? problem)
    {
        value = null;
        problem = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        problem = Malformed(context, $"Query parameter '{name}'");
        return false;
    }

    public static bool TryParseRouteInt64(
        HttpContext context, string name, string raw, out long value, [NotNullWhen(false)] out IResult? problem)
    {
        problem = null;
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        problem = Malformed(context, $"Route value '{name}'");
        return false;
    }

    private static IResult Malformed(HttpContext context, string value)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            $"{value} must be a whole number.");
}
