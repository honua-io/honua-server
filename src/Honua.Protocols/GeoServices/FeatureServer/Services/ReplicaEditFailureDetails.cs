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
    {
        var details = ImmutableArray.CreateBuilder<string>();
        AppendFailures(details, "add", response.AddResults, static (_, index) => $"#{index}");
        AppendFailures(details, "update", response.UpdateResults, static (result, _) => $"objectId {result.ObjectId}");
        AppendFailures(details, "delete", response.DeleteResults, static (result, _) => $"objectId {result.ObjectId}");
        return details.ToImmutable();
    }

    private static void AppendFailures(
        ImmutableArray<string>.Builder details,
        string operation,
        EditResult[]? results,
        Func<EditResult, int, string> identify)
    {
        if (results is null)
        {
            return;
        }

        for (var index = 0; index < results.Length; index++)
        {
            if (results[index] is { Success: false } failed)
            {
                details.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{operation} {identify(failed, index)}: {failed.Error?.Description ?? "rejected"} (code {failed.Error?.Code ?? 0})"));
            }
        }
    }
}
