// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Honua.Infrastructure.RateLimiting;

// Names the limit a request was metered against: Policy tags the rejection metric, Description and Remedy
// tell a refused caller which limit it hit and which setting an operator changes.
internal readonly partial record struct RateLimitLabel(string Policy, string Description, string Remedy)
{
    private const string TurnGeneralOff = $"or turn general request limits off with {RateLimitingOptions.SectionName}:Enabled.";

    internal static readonly RateLimitLabel Global = General("global", "the general request limit", nameof(RateLimitingOptions.GlobalRequestsPerMinute));
    internal static readonly RateLimitLabel Upload = General("upload", "the upload request limit", nameof(RateLimitingOptions.UploadRequestsPerMinute));
    internal static readonly RateLimitLabel Metadata = General("metadata", "the metadata request limit", nameof(RateLimitingOptions.MetadataRequestsPerMinute));
    internal static readonly RateLimitLabel Query = General("query", "the feature query limit", nameof(RateLimitingOptions.QueryRequestsPerMinute));

    internal static readonly RateLimitLabel PolicyStore = new(
        "policy_store",
        "the rate limit policy that applies to this caller",
        $"Operators change it through the rate limits admin API (/api/v1/admin/rate-limits) {TurnGeneralOff}");

    internal static readonly RateLimitLabel FixedEndpoint = new(
        "endpoint",
        "this endpoint's fixed limit",
        $"Operators can turn endpoint throttles off with {RateLimitThrottleOptions.SectionName}:Enabled.");

    private static readonly FrozenDictionary<EndpointThrottle, RateLimitLabel> ThrottleLabels =
        Enum.GetValues<EndpointThrottle>().ToFrozenDictionary(throttle => throttle, ForThrottle);

    internal static RateLimitLabel For(EndpointThrottle throttle) => ThrottleLabels[throttle];

    internal string DescribeRejection(int retryAfterSeconds)
        => $"Too many requests: this caller reached {Description}. Retry after {retryAfterSeconds} seconds. {Remedy}";

    private static RateLimitLabel General(string policy, string description, string setting)
        => new(policy, description, $"Operators change it with {RateLimitingOptions.SectionName}:{setting} {TurnGeneralOff}");

    private static RateLimitLabel ForThrottle(EndpointThrottle throttle)
    {
        var words = WordBoundary().Replace(throttle.ToString(), " $1").ToLowerInvariant();
        return new(
            words.Replace(' ', '_'),
            $"the {words} throttle",
            $"Operators change it with {RateLimitThrottleOptions.SettingFor(throttle)}.");
    }

    [GeneratedRegex("(?<=[a-z])([A-Z])")]
    private static partial Regex WordBoundary();
}
