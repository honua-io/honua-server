// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Names each rejected uploaded row and the reason the shared edit pipeline gave, so a field client can
// correct the row instead of guessing which part of the upload failed.
internal static class ReplicaEditFailureDetails
{
    internal static ImmutableArray<string> FromErrorResult(IResult result)
        => result is IValueHttpResult { Value: ApiErrorResponse { Error: { } error } }
            ? [error.Message, .. error.Details ?? []]
            : [];

    internal static ImmutableArray<string> FromResponse(ApplyEditsResponse response)
        => [
            .. DescribeFailures("add", response.AddResults, static (_, index) => $"#{index}"),
            .. DescribeFailures("update", response.UpdateResults, static (result, _) => $"objectId {result.ObjectId}"),
            .. DescribeFailures("delete", response.DeleteResults, static (result, _) => $"objectId {result.ObjectId}")
        ];

    private static IEnumerable<string> DescribeFailures(
        string operation,
        EditResult[]? results,
        Func<EditResult, int, string> identify)
        => (results ?? [])
            .Select((result, index) => (result, index))
            .Where(static entry => !entry.result.Success)
            .Select(entry => string.Create(CultureInfo.InvariantCulture,
                $"{operation} {identify(entry.result, entry.index)}: {entry.result.Error?.Description ?? "rejected"} (code {entry.result.Error?.Code ?? 0})"));
}
