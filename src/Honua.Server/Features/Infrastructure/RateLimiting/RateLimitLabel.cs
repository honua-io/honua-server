// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Honua.Infrastructure.RateLimiting;

// Names the limit a request was metered against, for the rejection metric.
internal readonly partial record struct RateLimitLabel(string Policy)
{
    internal static readonly RateLimitLabel Global = new("global");
    internal static readonly RateLimitLabel PolicyStore = new("policy_store");
    internal static readonly RateLimitLabel Upload = new("upload");
    internal static readonly RateLimitLabel Metadata = new("metadata");
    internal static readonly RateLimitLabel Query = new("query");
    internal static readonly RateLimitLabel FixedEndpoint = new("endpoint");

    private static readonly FrozenDictionary<EndpointThrottle, RateLimitLabel> ThrottleLabels =
        Enum.GetValues<EndpointThrottle>().ToFrozenDictionary(
            throttle => throttle,
            throttle => new RateLimitLabel(WordBoundary().Replace(throttle.ToString(), "_$1").ToLowerInvariant()));

    internal static RateLimitLabel For(EndpointThrottle throttle) => ThrottleLabels[throttle];

    [GeneratedRegex("(?<=[a-z])([A-Z])")]
    private static partial Regex WordBoundary();
}
