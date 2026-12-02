// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Helpers;

internal static partial class ReverseProxyDiagnosticsLog
{
    [LoggerMessage(
        EventId = 4350,
        Level = LogLevel.Warning,
        Message = "Reverse-proxy URL mismatch detected ({Details}). Remediation: {RemediationHint}")]
    public static partial void ProxyUrlMismatchDetected(
        ILogger logger,
        string details,
        string remediationHint);

    [LoggerMessage(
        EventId = 4351,
        Level = LogLevel.Warning,
        Message = "Reverse-proxy startup configuration advisory ({Advisory}): {RemediationHint}")]
    public static partial void StartupProxyConfigurationWarning(
        ILogger logger,
        string advisory,
        string remediationHint);
}
