// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Operations;

// A stored result holds the response its submitter received. Its submitter and a full administrator read it
// whole; other callers follow the operation by its ids, status, summary and error code.
internal static class OperationResultAccess
{
    private static readonly HashSet<string> ProgressDetails = new(StringComparer.Ordinal)
    {
        "statusCode", "errorKind", "errorCode", "retryable", "retryAfterSeconds", "notBeforeUtc",
        "status", "statusUrl", "cancelUrl", "serviceName", "serviceLayerIndex", "metadataRevision", "readbackStatus",
        "rowCount", "rowsMaterialized", "rowsTotal", "featureCount", "warningCount", "rowErrorCount",
    };

    private static readonly string[] ErrorCodeDetails = ["errorCode", "errorKind", "statusCode"];

    public static OperationStatus ForCaller(HttpContext context, OperationHandle handle, OperationStatus status)
        => AdminDataReadAuthority.CoversEveryLayer(context) || CanonicalSecurityActor.IsActor(context.User, handle.SubmittedBy)
            ? status
            : WithoutStoredResponse(status);

    private static OperationStatus WithoutStoredResponse(OperationStatus status)
    {
        var details = status.Result?.Details ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var ran = RanAndDidNotSucceed(status.Status);
        var outcome = DescribeOutcome(status.Status, details);
        return status with
        {
            Reason = ran && status.Reason is not null ? outcome : status.Reason,
            ResourceIds = ProgressOf(status.ResourceIds),
            Result = status.Result is null ? null : status.Result with
            {
                Summary = ran ? outcome : status.Result.Summary,
                Details = ProgressOf(details),
            },
        };
    }

    // These states carry the text of the failure. The reason of an earlier state names the policy decision.
    private static bool RanAndDidNotSucceed(OperationHandleStatus status)
        => status is OperationHandleStatus.Failed or OperationHandleStatus.Cancelled or OperationHandleStatus.Indeterminate;

    private static string DescribeOutcome(OperationHandleStatus status, IReadOnlyDictionary<string, string> details)
    {
        var code = ErrorCodeDetails.Select(name => details.GetValueOrDefault(name)).FirstOrDefault(static value => value is { Length: > 0 });
        return code is null ? $"The operation ended as {status}." : $"The operation ended as {status} ({code}).";
    }

    private static Dictionary<string, string> ProgressOf(IReadOnlyDictionary<string, string> values)
        => values
            .Where(static pair => ProgressDetails.Contains(pair.Key) || IsIdentifier(pair.Key))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);

    private static bool IsIdentifier(string name) => name is "id" || name.EndsWith("Id", StringComparison.Ordinal);
}
