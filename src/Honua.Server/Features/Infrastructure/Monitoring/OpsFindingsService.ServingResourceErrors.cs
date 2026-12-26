// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleServingResourceErrors = "serving-resource-errors";

    private readonly ServingResourceErrorTracker _resourceErrors = ServingResourceErrorTracker.Shared;

    private void EvaluateServingResourceErrors(
        DateTimeOffset now,
        OpsFindingsOptions options,
        List<OpsFinding> findings)
    {
        foreach (var snapshot in _resourceErrors.ReadSnapshots(now))
        {
            if (snapshot.RequestCount < options.ServingResourceErrorMinRequests
                || snapshot.ServerErrorCount < options.ServingResourceErrorMinCount)
            {
                continue;
            }

            var errorRate = (double)snapshot.ServerErrorCount / snapshot.RequestCount;
            if (errorRate < options.ServingResourceErrorRateThreshold)
            {
                continue;
            }

            findings.Add(ToResourceErrorFinding(snapshot, errorRate, now));
        }
    }

    private static OpsFinding ToResourceErrorFinding(
        ServingResourceErrorSnapshot snapshot,
        double errorRate,
        DateTimeOffset now)
    {
        var label = snapshot.Resource.LayerId is { } layerId
            ? $"{snapshot.Resource.ServiceName} layer {layerId}"
            : snapshot.Resource.ServiceName;
        var subject = new OpsFindingSubject
        {
            TargetId = snapshot.Resource.ServiceName,
            WorkloadId = snapshot.Resource.LayerId,
        };
        var explanation = string.Create(
            CultureInfo.InvariantCulture,
            $"{snapshot.ServerErrorCount} of {snapshot.RequestCount} requests ({errorRate:P1}) for {label} failed with server errors in the last 5 minutes.");
        return new OpsFinding
        {
            Id = OpsFindingId.Create(RuleServingResourceErrors, subject),
            Rule = RuleServingResourceErrors,
            Severity = OpsFindingSeverity.Warning,
            Title = $"Requests for {label} keep failing",
            Explanation = explanation,
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = [$"service:{snapshot.Resource.ServiceName}"],
        };
    }
}
