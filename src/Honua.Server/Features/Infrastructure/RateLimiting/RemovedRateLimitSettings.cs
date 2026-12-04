// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.RateLimiting;

internal static class RemovedRateLimitSettings
{
    private static readonly string[] CurrentGroups = ["General", "Throttles"];
    private static readonly string[] MovedToGeneral =
    [
        nameof(RateLimitingOptions.Enabled),
        nameof(RateLimitingOptions.GlobalRequestsPerMinute),
        nameof(RateLimitingOptions.QueryRequestsPerMinute),
        nameof(RateLimitingOptions.UploadRequestsPerMinute),
        nameof(RateLimitingOptions.MetadataRequestsPerMinute),
    ];

    internal static IReadOnlyList<string> Describe(IConfiguration configuration)
        => configuration.GetSection(RateLimitingOptions.ParentSectionName).GetChildren()
            .Where(setting => !CurrentGroups.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
            .Select(setting => $"{setting.Path} is no longer read and has no effect. {ReplacementFor(setting.Key)}")
            .ToList();

    private static string ReplacementFor(string key)
    {
        var groups = $"General request limits are set under {RateLimitingOptions.SectionName}:* (off by default) and " +
                     $"sign-in, token, invalid-credential and AI proxy throttles under {RateLimitThrottleOptions.SectionName}:* (on by default).";
        if (MovedToGeneral.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            return $"Use {RateLimitingOptions.SectionName}:{key} instead. {groups}";
        }

        return key.Equals("StatusCode", StringComparison.OrdinalIgnoreCase)
            ? $"Rejections always use 429 with Retry-After. {groups}"
            : groups;
    }
}
