// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Collaboration;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal static class OgcFeatureLockGuard
{
    public const string ProblemType = "https://honua.io/problems/feature-locked";

    public static async Task<IResult?> RejectIfLockedAsync(
        HttpContext context,
        FeatureEditLockTarget target,
        CancellationToken cancellationToken)
        => await FeatureEditLockEnforcement.DescribeRequestConflictAsync(context, target, cancellationToken).ConfigureAwait(false) is { } description
            ? Results.Problem(statusCode: 423, title: "Locked", type: ProblemType, detail: description)
            : null;
}
