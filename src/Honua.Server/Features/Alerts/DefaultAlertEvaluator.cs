// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using NetTopologySuite.IO;

namespace Honua.Alerts;

internal sealed partial class DefaultAlertEvaluator(ILogger<DefaultAlertEvaluator>? logger = null) : IAlertEvaluator
{
    private static readonly WKBReader _wkbReader = new();
    private readonly ILogger<DefaultAlertEvaluator>? _logger = logger;

    public Task<AlertEvaluationResult> EvaluateAsync(
        AlertChange change,
        Feature? feature,
        AlertRuleDefinition rule,
        AlertZoneDefinition? zone,
        AlertStateSnapshot? currentState,
        DateTimeOffset evaluatedAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Strictly older than the stored generation is a replay. Equal generation is
        // how dwell sweeps re-evaluate the same state, so it must still run.
        if (currentState is not null && change.Generation < currentState.LastGeneration)
        {
            return Task.FromResult(new AlertEvaluationResult());
        }

        var previousInside = currentState?.Inside ?? false;
        var insideNow = DetermineInside(new InsideEvaluationInput
        {
            Change = change,
            Feature = feature,
            Rule = rule,
            Zone = zone,
        }) ?? previousInside;
        var preservePreviousCondition = false;
        var enteredAt = ResolveEnteredAt(previousInside, insideNow, NotAfter(currentState?.EnteredAt, evaluatedAt), evaluatedAt);
        var lastAlertAt = NotAfter(currentState?.LastAlertAt, evaluatedAt);
        var thresholdStateJson = currentState?.ThresholdStateJson ?? "{}";
        var armedPending = false;

        AlertEventEnvelope? generatedEvent = null;

        switch (rule.TriggerType)
        {
            case AlertTriggerType.Enter:
                if (!previousInside && insideNow)
                {
                    if (CanEmit(rule.CooldownSeconds, lastAlertAt, evaluatedAt))
                    {
                        generatedEvent = CreateEvent(change, rule, OccurredAt(change), "enter", feature, zone,
                            OccurrenceToken(change), AlertIncidentStatus.Started, 0);
                    }
                    else
                    {
                        preservePreviousCondition = true;
                        thresholdStateJson = ArmPendingEdge(thresholdStateJson, "enter", PendingDueAt(rule, lastAlertAt, evaluatedAt));
                        armedPending = true;
                    }
                }
                break;

            case AlertTriggerType.Exit:
                if (previousInside && !insideNow)
                {
                    if (CanEmit(rule.CooldownSeconds, lastAlertAt, evaluatedAt))
                    {
                        var durationMs = NonNegativeDuration(evaluatedAt, currentState?.EnteredAt ?? evaluatedAt);
                        generatedEvent = CreateEvent(change, rule, OccurredAt(change), "exit", feature, zone,
                            OccurrenceToken(change), AlertIncidentStatus.Ended, durationMs);
                    }
                    else
                    {
                        preservePreviousCondition = true;
                        thresholdStateJson = ArmPendingEdge(thresholdStateJson, "exit", PendingDueAt(rule, lastAlertAt, evaluatedAt));
                        armedPending = true;
                    }
                }
                break;

            case AlertTriggerType.Dwell:
                if (insideNow && zone is { IsActive: true })
                {
                    // ResolveEnteredAt always returns a non-null value when insideNow is
                    // true, so the "?? evaluatedAt" fallback here can never trigger.
                    var dwellSeconds = TryGetIntCondition(rule.ConditionsJson, "dwellSeconds", 0);
                    var elapsedSeconds = (evaluatedAt - enteredAt!.Value).TotalSeconds;
                    if (elapsedSeconds >= dwellSeconds && CanEmit(rule.CooldownSeconds, lastAlertAt, evaluatedAt))
                    {
                        var durationMs = NonNegativeDuration(evaluatedAt, enteredAt!.Value);
                        var status = lastAlertAt.HasValue && lastAlertAt.Value >= enteredAt!.Value
                            ? AlertIncidentStatus.Ongoing
                            : AlertIncidentStatus.Started;
                        generatedEvent = CreateEvent(change, rule, OccurredAt(change), "dwell", feature, zone,
                            OccurrenceToken(change), status, durationMs);
                    }
                }
                break;

            case AlertTriggerType.Threshold:
                {
                    var (previousBreached, previousBreachedSince) = ParseThresholdState(currentState?.ThresholdStateJson);
                    var breachedNow = EvaluateThreshold(rule.ConditionsJson, feature);
                    var wantsStart = !previousBreached && breachedNow;
                    var wantsResolve = previousBreached && !breachedNow;

                    // A cooldown-suppressed edge stays pending. Advancing the breach flag
                    // here would drop the transition until some later, unrelated edge.
                    if ((wantsStart || wantsResolve) && !CanEmit(rule.CooldownSeconds, lastAlertAt, evaluatedAt))
                    {
                        // Leave the breach flag where it is and record when the edge may fire.
                        // The sweep reevaluates that due time even when no later edit arrives.
                        thresholdStateJson = ArmPendingEdge(
                            thresholdStateJson,
                            wantsResolve ? "resolve" : "start",
                            PendingDueAt(rule, lastAlertAt, evaluatedAt));
                        armedPending = true;
                        break;
                    }

                    // Track the breach-start timestamp separately from the last-emitted
                    // timestamp: if cooldown suppresses the "threshold" start event the
                    // resolve event still needs the correct incident duration.
                    DateTimeOffset? breachedSince = breachedNow
                        ? (previousBreached ? previousBreachedSince ?? evaluatedAt : evaluatedAt)
                        : null;
                    thresholdStateJson = CreateThresholdStateJson(breachedNow, breachedSince);

                    if (wantsStart)
                    {
                        generatedEvent = CreateEvent(change, rule, OccurredAt(change), "threshold", feature, zone,
                            OccurrenceToken(change), AlertIncidentStatus.Started, 0);
                    }
                    else if (wantsResolve)
                    {
                        var durationMs = NonNegativeDuration(evaluatedAt, previousBreachedSince ?? evaluatedAt);
                        generatedEvent = CreateEvent(change, rule, OccurredAt(change), "threshold_resolved", feature, zone,
                            OccurrenceToken(change), AlertIncidentStatus.Ended, durationMs);
                    }

                    break;
                }

            default:
                break;
        }

        if (generatedEvent is not null)
        {
            lastAlertAt = evaluatedAt;
        }

        if (!armedPending)
        {
            thresholdStateJson = ClearPendingEdge(thresholdStateJson);
        }

        var updatedState = new AlertStateSnapshot
        {
            RuleId = rule.RuleId,
            LayerId = change.LayerId,
            ObjectId = change.ObjectId,
            Inside = preservePreviousCondition ? previousInside : insideNow,
            EnteredAt = preservePreviousCondition ? NotAfter(currentState?.EnteredAt, evaluatedAt) : enteredAt,
            LastAlertAt = lastAlertAt,
            LastGeneration = change.Generation,
            ThresholdStateJson = thresholdStateJson
        };

        var events = generatedEvent is null
            ? ImmutableArray<AlertEventEnvelope>.Empty
            : ImmutableArray.Create(generatedEvent);

        return Task.FromResult(new AlertEvaluationResult
        {
            UpdatedState = updatedState,
            Events = events
        });
    }

    private static AlertEventEnvelope CreateEvent(
        AlertChange change,
        AlertRuleDefinition rule,
        DateTimeOffset occurredAt,
        string transition,
        Feature? feature,
        AlertZoneDefinition? zone,
        long occurrenceToken,
        AlertIncidentStatus incidentStatus,
        long incidentDurationMs)
    {
        var dedupeKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{rule.RuleId}:{change.ObjectId}:{rule.TriggerType}:{change.Generation}:{occurrenceToken}");

        var payload = new JsonObject
        {
            ["serviceId"] = rule.ServiceId,
            ["layerId"] = change.LayerId,
            ["objectId"] = change.ObjectId,
            ["ruleId"] = rule.RuleId,
            ["ruleName"] = rule.RuleName,
            ["trigger"] = rule.TriggerType.ToString(),
            ["transition"] = transition,
            ["incidentStatus"] = incidentStatus.ToString(),
            ["incidentDurationMs"] = incidentDurationMs,
            ["generation"] = change.Generation,
            ["occurredAt"] = occurredAt,
            ["zoneId"] = zone?.ZoneId,
            ["zoneName"] = zone?.ZoneName,
            ["featurePresent"] = feature.HasValue
        };
        AddFeatureSnapshot(payload, feature);
        AddLineage(payload, "sourceEventId", change.SourceEventId);
        AddLineage(payload, "operationInstanceId", change.OperationInstanceId);
        AddLineage(payload, "correlationId", change.CorrelationId);
        AddLineage(payload, "auditId", change.AuditId);
        AddLineage(payload, "proposalId", change.ProposalId);

        return new AlertEventEnvelope
        {
            DedupeKey = dedupeKey,
            RuleId = rule.RuleId,
            ZoneId = rule.ZoneId,
            ServiceId = rule.ServiceId,
            LayerId = change.LayerId,
            ObjectId = change.ObjectId,
            TriggerType = rule.TriggerType,
            Generation = change.Generation,
            Severity = rule.Severity,
            OccurredAt = occurredAt,
            PayloadJson = payload.ToJsonString(),
            IncidentStatus = incidentStatus,
            IncidentDurationMs = incidentDurationMs,
            SourceEventId = change.SourceEventId,
            OperationInstanceId = change.OperationInstanceId,
            CorrelationId = change.CorrelationId,
            AuditId = change.AuditId,
            ProposalId = change.ProposalId
        };
    }

    private static DateTimeOffset OccurredAt(AlertChange change)
        => change.ChangedAt.ToUniversalTime();

    private static long OccurrenceToken(AlertChange change)
        => change.ChangedAt.ToUnixTimeSeconds();

    // A stored instant later than the evaluation means the clock went backwards. Restarting the
    // timer at the evaluation keeps cooldown and dwell from waiting out the size of the jump.
    private static DateTimeOffset? NotAfter(DateTimeOffset? stored, DateTimeOffset evaluatedAt)
        => stored > evaluatedAt ? evaluatedAt : stored;

    private static long NonNegativeDuration(DateTimeOffset evaluatedAt, DateTimeOffset startedAt)
        => Math.Max(0, (long)(evaluatedAt - startedAt).TotalMilliseconds);

    private static void AddFeatureSnapshot(JsonObject payload, Feature? feature)
    {
        if (!feature.HasValue)
        {
            return;
        }

        var attributes = new JsonObject();
        foreach (var pair in feature.Value.Attributes)
        {
            attributes[pair.Key] = ToJsonNode(pair.Value);
        }

        payload["attributes"] = attributes;
        if (feature.Value.Geometry is { Length: > 0 } geometry)
        {
            payload["geometryWkbHex"] = Convert.ToHexString(geometry);
        }
    }

    private static JsonNode? ToJsonNode(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonElement element:
                return JsonNode.Parse(element.GetRawText());
            case string text:
                return JsonValue.Create(text);
            case bool flag:
                return JsonValue.Create(flag);
            case byte or sbyte or short or ushort or int or uint or long:
                return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            case ulong unsigned:
                return JsonValue.Create(unsigned);
            case float or double:
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return double.IsFinite(number) ? JsonValue.Create(number) : null;
            case decimal decimalValue:
                return JsonValue.Create(decimalValue);
            default:
                return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }

    private static void AddLineage(JsonObject payload, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            payload[name] = value;
        }
    }

    private sealed class InsideEvaluationInput
    {
        public required AlertChange Change { get; init; }
        public required Feature? Feature { get; init; }
        public required AlertRuleDefinition Rule { get; init; }
        public required AlertZoneDefinition? Zone { get; init; }
    }

    // Returns null when the previous inside state must be preserved.
    private bool? DetermineInside(InsideEvaluationInput input)
    {
        if (input.Change.Operation == AlertChangeOperation.Delete)
        {
            return false;
        }

        if (input.Zone is null || !input.Zone.IsActive)
        {
            return null;
        }

        if (!input.Feature.HasValue || input.Zone.Geometry is null || input.Feature.Value.Geometry is null)
        {
            return false;
        }

        return EvaluateZoneIntersection(input);
    }

    private bool? EvaluateZoneIntersection(InsideEvaluationInput input)
    {
        var zone = input.Zone!;
        try
        {
            var zoneGeometry = _wkbReader.Read(zone.Geometry!);
            if (zone.GeometrySrid.HasValue && zoneGeometry.SRID <= 0)
            {
                zoneGeometry.SRID = zone.GeometrySrid.Value;
            }

            var featureGeometry = _wkbReader.Read(input.Feature!.Value.Geometry!);
            if (HasSridMismatch(zoneGeometry.SRID, featureGeometry.SRID))
            {
                LogSridMismatchIfEnabled(input, zoneGeometry.SRID, featureGeometry.SRID);
                return null;
            }

            return zoneGeometry.Intersects(featureGeometry);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (ParseException)
        {
            return false;
        }
    }

    private static bool HasSridMismatch(int zoneSrid, int featureSrid)
        => zoneSrid > 0 && featureSrid > 0 && zoneSrid != featureSrid;

    private void LogSridMismatchIfEnabled(InsideEvaluationInput input, int zoneSrid, int featureSrid)
    {
        if (_logger is not null)
        {
            LogGeofenceSridMismatch(
                _logger,
                input.Rule.RuleId,
                input.Zone!.ZoneId,
                zoneSrid,
                input.Change.LayerId,
                featureSrid);
        }
    }

    private static DateTimeOffset? ResolveEnteredAt(
        bool previousInside,
        bool insideNow,
        DateTimeOffset? existingEnteredAt,
        DateTimeOffset evaluatedAt)
    {
        if (!insideNow)
        {
            return null;
        }

        if (!previousInside)
        {
            return evaluatedAt;
        }

        return existingEnteredAt ?? evaluatedAt;
    }

    internal static bool HasPendingCooldown(string? stateJson)
    {
        if (string.IsNullOrWhiteSpace(stateJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(stateJson);
            return document.RootElement.TryGetProperty("pendingDueAt", out var due)
                && due.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(due.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DateTimeOffset PendingDueAt(AlertRuleDefinition rule, DateTimeOffset? lastAlertAt, DateTimeOffset evaluatedAt)
        => (lastAlertAt ?? evaluatedAt).AddSeconds(Math.Max(rule.CooldownSeconds, 0));

    private static string ArmPendingEdge(string stateJson, string edge, DateTimeOffset dueAt)
    {
        var node = ParseStateObject(stateJson);
        node["pendingEdge"] = edge;
        node["pendingDueAt"] = dueAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return node.ToJsonString();
    }

    private static string ClearPendingEdge(string stateJson)
    {
        var node = ParseStateObject(stateJson);
        node.Remove("pendingEdge");
        node.Remove("pendingDueAt");
        return node.ToJsonString();
    }

    private static JsonObject ParseStateObject(string? stateJson)
    {
        if (string.IsNullOrWhiteSpace(stateJson))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(stateJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static bool CanEmit(int cooldownSeconds, DateTimeOffset? lastAlertAt, DateTimeOffset evaluatedAt)
    {
        if (cooldownSeconds <= 0 || !lastAlertAt.HasValue)
        {
            return true;
        }

        return (evaluatedAt - lastAlertAt.Value).TotalSeconds >= cooldownSeconds;
    }

    private static int TryGetIntCondition(string json, string propertyName, int defaultValue)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return defaultValue;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(propertyName, out var property))
            {
                return defaultValue;
            }

            return property.ValueKind switch
            {
                JsonValueKind.Number when property.TryGetInt32(out var intValue) => intValue,
                JsonValueKind.String when int.TryParse(property.GetString(), CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => defaultValue
            };
        }
        catch (JsonException)
        {
            return defaultValue;
        }
    }

    private static (bool Breached, DateTimeOffset? BreachedSince) ParseThresholdState(string? stateJson)
    {
        if (string.IsNullOrWhiteSpace(stateJson))
        {
            return (false, null);
        }

        try
        {
            using var document = JsonDocument.Parse(stateJson);
            var root = document.RootElement;
            var breached = root.TryGetProperty("breached", out var breachedProp)
                && breachedProp.ValueKind == JsonValueKind.True;

            DateTimeOffset? breachedSince = null;
            if (root.TryGetProperty("breachedSince", out var sinceProp)
                && sinceProp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(
                    sinceProp.GetString(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsed))
            {
                breachedSince = parsed;
            }

            return (breached, breachedSince);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private static string CreateThresholdStateJson(bool breached, DateTimeOffset? breachedSince)
    {
        var state = new JsonObject
        {
            ["breached"] = breached
        };

        if (breached && breachedSince.HasValue)
        {
            state["breachedSince"] = breachedSince.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        return state.ToJsonString();
    }

    private static bool EvaluateThreshold(string conditionsJson, Feature? feature)
    {
        if (!feature.HasValue || feature.Value.Attributes.Count == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(conditionsJson);
            if (!document.RootElement.TryGetProperty("field", out var fieldProperty) ||
                !document.RootElement.TryGetProperty("operator", out var operatorProperty) ||
                !document.RootElement.TryGetProperty("value", out var valueProperty))
            {
                return false;
            }

            var fieldName = fieldProperty.GetString();
            var comparisonOperator = operatorProperty.GetString();

            if (string.IsNullOrWhiteSpace(fieldName) || string.IsNullOrWhiteSpace(comparisonOperator))
            {
                return false;
            }

            if (!TryGetAttributeValue(feature.Value, fieldName, out var attributeValue) ||
                !TryConvertToDouble(attributeValue, out var left) ||
                !TryConvertToDouble(valueProperty, out var right))
            {
                return false;
            }

            return comparisonOperator switch
            {
                ">" => left > right,
                ">=" => left >= right,
                "<" => left < right,
                "<=" => left <= right,
                "==" => Math.Abs(left - right) < double.Epsilon,
                "!=" => Math.Abs(left - right) >= double.Epsilon,
                _ => false
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetAttributeValue(Feature feature, string fieldName, out object? value)
    {
        if (feature.Attributes.TryGetValue(fieldName, out value))
        {
            return true;
        }

        // Not a straightforward .Where(...) rewrite: this is a Try-style lookup with an
        // early return on first case-insensitive match, falling through to a "not found"
        // result otherwise — a .Where()/FirstOrDefault() pair would need an extra
        // existence check to distinguish "found with null value" from "not found".
        foreach (var pair in (feature.Attributes).Where(pair => string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase)))
        {
            value = pair.Value;
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryConvertToDouble(object? value, out double parsed)
    {
        switch (value)
        {
            case null:
                parsed = 0;
                return false;
            case JsonElement jsonElement:
                return TryConvertToDouble(jsonElement, out parsed);
            case byte byteValue:
                parsed = byteValue;
                return true;
            case short shortValue:
                parsed = shortValue;
                return true;
            case int intValue:
                parsed = intValue;
                return true;
            case long longValue:
                parsed = longValue;
                return true;
            case float floatValue:
                parsed = floatValue;
                return double.IsFinite(parsed);
            case double doubleValue:
                parsed = doubleValue;
                return double.IsFinite(parsed);
            case decimal decimalValue:
                parsed = (double)decimalValue;
                return true;
            case string stringValue:
                return double.TryParse(stringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                       && double.IsFinite(parsed);
            default:
                parsed = 0;
                return false;
        }
    }

    private static bool TryConvertToDouble(JsonElement value, out double parsed)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out parsed))
        {
            return double.IsFinite(parsed);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                   && double.IsFinite(parsed);
        }

        parsed = 0;
        return false;
    }

    [LoggerMessage(EventId = 9446, Level = LogLevel.Warning, Message = "Skipping geofence evaluation for rule {RuleId} on layer {LayerId}: zone {ZoneId} SRID {ZoneSrid} does not match feature SRID {FeatureSrid}.")]
    private static partial void LogGeofenceSridMismatch(ILogger logger, long ruleId, long zoneId, int zoneSrid, int layerId, int featureSrid);
}
