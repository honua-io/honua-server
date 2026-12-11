// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Infrastructure.Monitoring;

// What an operator needs from a cost anomaly event: which service, how much and when.
internal sealed record OpsCostAnomaly(string AnomalyId, string Service, string Explanation)
{
    internal const string Rule = "cost-anomaly";

    private const string ApprovalCaution = " before approving any capacity or commitment changes.";

    internal static OpsCostAnomaly Read(JsonElement detail)
    {
        var anomalyId = Text(detail, "anomalyId");
        var rootCause = detail.TryGetProperty("rootCauses", out var causes) && causes.ValueKind == JsonValueKind.Array
            ? causes.EnumerateArray().FirstOrDefault(cause => cause.ValueKind == JsonValueKind.Object)
            : default;
        var service = Text(rootCause, "service") is { Length: > 0 } rootService ? rootService : Text(detail, "dimensionalValue");
        var impact = detail.TryGetProperty("impact", out var value) ? value : default;
        var spend = SpendClause(Amount(impact, "totalActualSpend"), Amount(impact, "totalExpectedSpend"), Amount(impact, "totalImpact"));
        var window = WindowClause(Date(detail, "anomalyStartDate"), Date(detail, "anomalyEndDate"));
        if (service.Length == 0 && spend.Length == 0 && window.Length == 0)
        {
            var lookup = anomalyId.Length > 0 ? $"anomaly {anomalyId}" : "the most recent anomaly";
            return new(anomalyId, service, "The cost anomaly event named no service, amount or time window. "
                + $"Open Cost Anomaly Detection in the AWS Billing console and look up {lookup} to see them{ApprovalCaution}");
        }

        var region = Text(rootCause, "region");
        var subject = service.Length == 0 ? "Spending" : $"Spending on {service}{(region.Length > 0 ? $" in {region}" : "")}";
        var check = service.Length == 0 ? "Review the affected services" : $"Review {service} usage";
        return new(anomalyId, service,
            $"{subject}{(spend.Length > 0 ? spend : " was unusual")}{window}. {check} in that window{ApprovalCaution}");
    }

    private static string SpendClause(decimal? actual, decimal? expected, decimal? impact)
    {
        var impactText = impact is { } total ? $"an impact of {Usd(total)}" : "";
        if (actual is { } spent && expected is { } forecast)
        {
            return $" was {Usd(spent)} against {Usd(forecast)} expected{(impactText.Length > 0 ? $" ({impactText})" : "")}";
        }

        return impactText.Length > 0 ? $" had {impactText} over expected spend" : "";
    }

    private static string WindowClause(DateTimeOffset? start, DateTimeOffset? end) => (start, end) switch
    {
        ({ } from, { } to) => $" between {Day(from)} and {Day(to)}",
        ({ } from, null) => $" from {Day(from)}",
        _ => "",
    };

    private static string Usd(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture) + " USD";

    private static string Day(DateTimeOffset date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal? Amount(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var amount)
            ? amount
            : null;

    private static DateTimeOffset? Date(JsonElement element, string name)
        => DateTimeOffset.TryParse(Text(element, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToUniversalTime()
            : null;

    private static string Text(JsonElement element, string name) => OpsExternalEventMapper.Text(element, name);
}
