// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed record OpsExternalEventTemplate(string Rule, string Title, string Explanation)
{
    public OpsFindingSeverity Severity { get; init; } = OpsFindingSeverity.Warning;

    internal static OpsExternalEventTemplate Info(string rule, string title, string explanation)
        => new(rule, title, explanation) { Severity = OpsFindingSeverity.Info };

    internal static OpsExternalEventTemplate Critical(string rule, string title, string explanation)
        => new(rule, title, explanation) { Severity = OpsFindingSeverity.Critical };
}
