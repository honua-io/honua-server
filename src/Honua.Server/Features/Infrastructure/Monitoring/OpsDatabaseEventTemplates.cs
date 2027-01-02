// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// The event id says what happened; a category groups events of very different weight, so it decides only the ids not listed.
internal static class OpsDatabaseEventTemplates
{
    internal static OpsExternalEventTemplate? Select(JsonElement detail)
        => ByEventId(OpsExternalEventMapper.Text(detail, "EventID")) ?? ByCategory(Categories(detail));

    private static OpsExternalEventTemplate? ByEventId(string eventId) => eventId switch
    {
        "RDS-EVENT-0017" or "RDS-EVENT-0218" => OpsExternalEventTemplate.Info("rds-storage-extended", "The database storage was extended", "RDS reports the allocated storage change finished."),
        "RDS-EVENT-0219" or "RDS-EVENT-0220" or "RDS-EVENT-0237" => OpsExternalEventTemplate.Info("rds-storage-scaling-deferred", "Automatic database storage scaling will retry later", "No action is needed; RDS retries on its own."),
        "RDS-EVENT-0221" => OpsExternalEventTemplate.Critical("rds-storage", "The database ran out of storage and shut down", "RDS stopped the instance because its storage is full. Requests that need the database fail until the storage is extended. Capacity changes require operator approval."),
        "RDS-EVENT-0223" or "RDS-EVENT-0224" => new("rds-storage", "The database reached its storage autoscaling limit", "RDS stopped or paused automatic storage scaling. Review free storage and the maximum allocated storage limit; capacity changes require operator approval."),
        OpsDatabaseKeyEventIds.LosingAccess or OpsDatabaseKeyEventIds.Inaccessible => OpsExternalEventTemplate.Critical("rds-key-inaccessible", "The database cannot use its encryption key", "RDS makes the database inaccessible when this lasts. Check that the KMS key is enabled and that its policy still allows RDS to use it."),
        OpsDatabaseKeyEventIds.Accessible => OpsExternalEventTemplate.Info("rds-key-accessible", "The database can use its encryption key again", "RDS reports the encryption key is accessible."),
        OpsDatabaseKeyEventIds.DatabaseDeleted => OpsExternalEventTemplate.Info("rds-deleted", "The database was deleted", "RDS reports the instance was deleted."),
        _ => null,
    };

    private static OpsExternalEventTemplate? ByCategory(string[] categories)
    {
        bool Has(string category) => categories.Contains(category, StringComparer.OrdinalIgnoreCase);

        if (Has("recovery"))
        {
            return OpsExternalEventTemplate.Info("rds-recovered", "The database recovered", "RDS reports the instance recovered.");
        }

        if (Has("failure"))
        {
            return OpsExternalEventTemplate.Critical("rds-failure", "The database reported a failure", "RDS reports the instance failed. Check the RDS event and instance status; requests that need the database fail until it recovers.");
        }

        if (Has("failover"))
        {
            return new(OpsFailoverFindings.Rule, "The database reported a failover", "Review the RDS event and confirm connections have recovered. Avoid configuration changes while recovery is still in progress.");
        }

        if (Has("low storage"))
        {
            return OpsExternalEventTemplate.Critical("rds-storage", "The database is low on storage", "Review free storage and the storage autoscaling limit. Capacity changes require operator approval.");
        }

        if (Has("availability"))
        {
            return new(OpsFailoverFindings.RestartRule, "The database restarted or shut down", "RDS reports the instance stopped, restarted or shut down. Confirm it is available and that connections have recovered.");
        }

        return Has("maintenance") || Has("notification") || Has("configuration change")
            ? OpsExternalEventTemplate.Info("rds-maintenance", "The database reported maintenance or a configuration event", "Review the RDS event and maintenance window for scheduled work or required operator action.")
            : null;
    }

    private static string[] Categories(JsonElement detail)
        => detail.TryGetProperty("EventCategories", out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(category => category.ValueKind == JsonValueKind.String).Select(category => category.GetString()!)]
            : [];
}
