// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Hosting;
using Honua.Server.Features.Admin.Services;

namespace Honua.Server.Features.Infrastructure.Monitoring;

// An identifier in any other form than the server generates may hold text somebody chose, so it is not sent.
internal static partial class SupportTelemetryIdentifiers
{
    // Any other source can be a host name, which often holds a private address.
    internal static string InstanceId(IServerInstanceIdentity identity)
        => identity.Source is ServerInstanceIdentitySources.Configuration or ServerInstanceIdentitySources.AwsEcsTask
            ? identity.InstanceId
            : OpsFindingId.Create("instance", identity.InstanceId);

    // A client can choose its own correlation id, and a batch request appends the client's part id after a colon.
    internal static string? CorrelationId(string correlationId)
    {
        var match = GeneratedCorrelationId().Match(correlationId);
        return match.Success ? match.Groups["id"].Value : null;
    }

    internal static string? FindingId(OpsFinding finding)
        => OpsFindingId.RuleOf(finding.Id) == finding.Rule ? finding.Id.Split(':')[0] : null;

    internal static string? InstanceUrl(string? configuredUrl)
        => Uri.TryCreate(configuredUrl?.Trim(), UriKind.Absolute, out var url)
           && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            ? ConfigurationSecretRedactor.RedactUrl(url).TrimEnd('/')
            : null;

    internal static string? Sha256Digest(string? configured)
        => configured is not null && Sha256DigestPattern().IsMatch(configured) ? configured : null;

    [GeneratedRegex(@"\Asha256:[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256DigestPattern();

    [GeneratedRegex(
        @"\A(?<id>[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|[0-9a-f]{2}-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2})(?::|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex GeneratedCorrelationId();
}
