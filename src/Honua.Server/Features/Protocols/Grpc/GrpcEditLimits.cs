// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Infrastructure.Validation;

namespace Honua.Server.Features.Protocols.Grpc;

internal static class GrpcEditLimits
{
    public static void EnsureWithin(EditCounts counts, EditLimits limits)
    {
        if (EditLimitPolicy.Evaluate(counts, limits) is { } violation)
        {
            throw Refusal(violation);
        }
    }

    public static RpcException Refusal(EditLimitViolation violation)
    {
        var limit = violation.Limit.ToString(CultureInfo.InvariantCulture);
        return new RpcException(new Status(
            StatusCode.InvalidArgument,
            violation.Kind == EditLimitViolationKind.FeaturesPerOperation
                ? $"Too many features in a single edit operation. Maximum per operation: {limit}."
                : $"Too many edits in a single request. Maximum per request: {limit}."));
    }
}
