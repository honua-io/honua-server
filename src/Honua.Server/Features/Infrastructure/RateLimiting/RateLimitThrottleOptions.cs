// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.RateLimiting;

// Authentication and abuse throttles. They stay on when general request limiting is off, because
// they bound credential guessing and expensive calls rather than ordinary data traffic.
// Each setting is named after its throttle: <EndpointThrottle>PerMinute.
internal sealed class RateLimitThrottleOptions
{
    public const string SectionName = "RateLimiting:Throttles";
    internal const int MaxRequestsPerMinute = 100_000;

    public bool Enabled { get; set; } = true;

    // Password sign-in carries no account name (it is the one built-in administrator), so it is keyed by
    // source address and sized for colleagues behind one office address; Authentication:FailedAttempts
    // bounds password guessing. Single sign-on start and code exchange carry no credential to guess.
    public int PasswordSignInPerMinute { get; set; } = 30;

    public int SingleSignOnPerMinute { get; set; } = 300;

    public int BearerIssuancePerMinute { get; set; } = 60;

    public int InvalidCredentialPerMinute { get; set; } = 1000;

    // GSR clients exchange a username and password (or an identity-provider token) for a portal token.
    public int PortalTokenPerMinute { get; set; } = 300;

    public int AiChatPerMinute { get; set; } = 30;

    public int CspViolationReportPerMinute { get; set; } = 60;

    internal int LimitFor(EndpointThrottle throttle) => throttle switch
    {
        EndpointThrottle.PasswordSignIn => PasswordSignInPerMinute,
        EndpointThrottle.SingleSignOn => SingleSignOnPerMinute,
        EndpointThrottle.BearerIssuance => BearerIssuancePerMinute,
        EndpointThrottle.InvalidCredential => InvalidCredentialPerMinute,
        EndpointThrottle.PortalToken => PortalTokenPerMinute,
        EndpointThrottle.AiChat => AiChatPerMinute,
        EndpointThrottle.CspViolationReport => CspViolationReportPerMinute,
        _ => throw new ArgumentOutOfRangeException(nameof(throttle), throttle, null)
    };

    internal static string SettingFor(EndpointThrottle throttle) => $"{SectionName}:{throttle}PerMinute";

    // Credential submissions and anonymous CSP violation reports are counted per source address even
    // when the caller already holds a session, so extra identities cannot buy extra attempts;
    // issuance and AI chat are counted per signed-in user.
    internal static bool IsKeyedBySourceAddress(EndpointThrottle throttle)
        => throttle is EndpointThrottle.PasswordSignIn or EndpointThrottle.SingleSignOn
            or EndpointThrottle.InvalidCredential or EndpointThrottle.PortalToken
            or EndpointThrottle.CspViolationReport;
}

internal sealed class RateLimitThrottleOptionsValidator : IValidateOptions<RateLimitThrottleOptions>
{
    public ValidateOptionsResult Validate(string? name, RateLimitThrottleOptions options)
    {
        var failures = Enum.GetValues<EndpointThrottle>()
            .Where(throttle => options.LimitFor(throttle) is <= 0 or > RateLimitThrottleOptions.MaxRequestsPerMinute)
            .Select(throttle => $"{RateLimitThrottleOptions.SettingFor(throttle)} must be between 1 and {RateLimitThrottleOptions.MaxRequestsPerMinute}.")
            .ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
