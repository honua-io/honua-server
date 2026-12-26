// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Alerts;

internal enum AlertPipelinePassBoundary
{
    AfterChangeRead
}

internal sealed partial class AlertPipeline : IAlertPipeline
{
    private readonly IAlertChangeReader _changeReader;
    private readonly IAlertRuleRepository _ruleRepository;
    private readonly IAlertStateStore _stateStore;
    private readonly IFeatureReader _featureReader;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IAlertEvaluator _evaluator;
    private readonly IAlertEditionPolicy _editionPolicy;
    private readonly AlertDispatchWriter _dispatchWriter;
    private readonly ILogger<AlertPipeline> _logger;

    internal Action<AlertPipelinePassBoundary>? FaultInjector { get; init; }

    public AlertPipeline(
        IAlertChangeReader changeReader,
        IAlertRuleRepository ruleRepository,
        IAlertStateStore stateStore,
        IFeatureReader featureReader,
        IMetadataV2GraphProvider graphProvider,
        IAlertEvaluator evaluator,
        IAlertEditionPolicy editionPolicy,
        AlertDispatchWriter dispatchWriter,
        ILogger<AlertPipeline> logger)
    {
        _changeReader = changeReader ?? throw new ArgumentNullException(nameof(changeReader));
        _ruleRepository = ruleRepository ?? throw new ArgumentNullException(nameof(ruleRepository));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        _editionPolicy = editionPolicy ?? throw new ArgumentNullException(nameof(editionPolicy));
        _dispatchWriter = dispatchWriter ?? throw new ArgumentNullException(nameof(dispatchWriter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<long> ProcessChangesAsync(
        long lastProcessedGeneration,
        int batchSize,
        DateTimeOffset evaluatedAt,
        CancellationToken cancellationToken = default)
    {
        var changes = await _changeReader
            .GetChangesAfterAsync(lastProcessedGeneration, batchSize, cancellationToken)
            .ConfigureAwait(false);

        if (changes.Count == 0)
        {
            return lastProcessedGeneration;
        }

        FaultInjector?.Invoke(AlertPipelinePassBoundary.AfterChangeRead);

        var serviceLookup = await BuildLayerServiceLookupAsync(cancellationToken).ConfigureAwait(false);
        var rulesByLookup = await LoadRulesForChangesAsync(changes, serviceLookup, cancellationToken).ConfigureAwait(false);
        var zones = await LoadZonesAsync(
                rulesByLookup.Values.SelectMany(static rules => rules).ToArray(),
                cancellationToken)
            .ConfigureAwait(false);
        var stateByKey = await LoadStatesForChangesAsync(changes, serviceLookup, rulesByLookup, cancellationToken).ConfigureAwait(false);
        var maxGeneration = lastProcessedGeneration;

        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (change.Generation > maxGeneration)
            {
                maxGeneration = change.Generation;
            }

            var rules = ResolveRulesForChange(change, serviceLookup, rulesByLookup);
            if (rules.Count == 0)
            {
                continue;
            }

            // A committed image belongs to this generation. Load it on its own, after row
            // visibility and field masks, and do not replace a hidden image with the live row.
            // The live row is only a fallback for changes recorded before that image existed.
            var feature = await SelectFeatureAsync(change, cancellationToken).ConfigureAwait(false);
            var pendingStateUpdates = new List<AlertStateSnapshot>(rules.Count);
            var pendingDispatches = new List<PendingAlertDispatch>();

            foreach (var rule in rules)
            {
                if (!rule.IsActive || !_editionPolicy.IsRuleAllowed(rule))
                {
                    continue;
                }

                stateByKey.TryGetValue(new AlertStateLookupKey(rule.RuleId, change.LayerId, change.ObjectId), out var currentState);

                // A replayed change at or behind the stored generation must not emit
                // again. Dwell sweeps do not come through this path.
                if (currentState is not null && change.Generation <= currentState.LastGeneration)
                {
                    continue;
                }

                var zone = ResolveZone(rule.ZoneId, zones);

                var evaluation = await _evaluator
                    .EvaluateAsync(change, feature, rule, zone, currentState, evaluatedAt, cancellationToken)
                    .ConfigureAwait(false);

                if (evaluation.UpdatedState is not null)
                {
                    pendingStateUpdates.Add(evaluation.UpdatedState);
                    stateByKey[new AlertStateLookupKey(
                        evaluation.UpdatedState.RuleId,
                        evaluation.UpdatedState.LayerId,
                        evaluation.UpdatedState.ObjectId)] = evaluation.UpdatedState;
                }

                if (evaluation.Events.IsDefaultOrEmpty)
                {
                    continue;
                }

                foreach (var alertEvent in evaluation.Events)
                {
                    pendingDispatches.Add(BoundDispatch(alertEvent, rule));
                }
            }

            if (pendingStateUpdates.Count == 0 && pendingDispatches.Count == 0)
            {
                continue;
            }

            await _dispatchWriter.PersistAsync(pendingStateUpdates, pendingDispatches, cancellationToken).ConfigureAwait(false);
        }

        return maxGeneration;
    }

    public async Task<int> SweepDwellAsync(
        DateTimeOffset evaluatedAt,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        // Rows of rules the scope excludes are never fetched, or they would hold the head of the
        // due queue and crowd out rows the sweep can act on.
        if (_editionPolicy.GetEvaluationScope() is not { } scope)
        {
            return 0;
        }

        var states = await _stateStore
            .GetDwellCandidatesAsync(new AlertDwellCandidateQuery(evaluatedAt, scope, batchSize), cancellationToken)
            .ConfigureAwait(false);

        if (states.Count == 0)
        {
            return 0;
        }

        var ruleById = (await _ruleRepository
                .GetRulesAsync(states.Select(static state => state.RuleId).Distinct().ToArray(), cancellationToken)
                .ConfigureAwait(false))
            .ToDictionary();
        var zones = await LoadZonesAsync(ruleById.Values.ToArray(), cancellationToken).ConfigureAwait(false);
        var featureCache = new Dictionary<(int LayerId, long ObjectId), Feature?>();
        var pendingStateUpdates = new List<AlertStateSnapshot>(states.Count);
        var pendingDispatches = new List<PendingAlertDispatch>();
        var evaluated = 0;
        foreach (var state in states)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!ruleById.TryGetValue(state.RuleId, out var rule))
            {
                continue;
            }

            if (rule is null || !rule.IsActive)
            {
                continue;
            }

            if (rule.TriggerType != AlertTriggerType.Dwell
                && !DefaultAlertEvaluator.HasPendingCooldown(state.ThresholdStateJson))
            {
                continue;
            }

            if (!scope.Allows(rule))
            {
                continue;
            }

            var zone = ResolveZone(rule.ZoneId, zones);
            var feature = await GetFeatureAsync(state.LayerId, state.ObjectId, featureCache, cancellationToken).ConfigureAwait(false);

            var syntheticChange = new AlertChange
            {
                Generation = state.LastGeneration,
                LayerId = state.LayerId,
                ObjectId = state.ObjectId,
                Operation = AlertChangeOperation.Update,
                ChangedAt = evaluatedAt
            };

            var evaluation = await _evaluator
                .EvaluateAsync(syntheticChange, feature, rule, zone, state, evaluatedAt, cancellationToken)
                .ConfigureAwait(false);

            if (evaluation.UpdatedState is not null)
            {
                pendingStateUpdates.Add(evaluation.UpdatedState);
            }

            foreach (var alertEvent in evaluation.Events)
            {
                pendingDispatches.Add(BoundDispatch(alertEvent, rule));
            }

            evaluated++;
        }

        await _dispatchWriter.PersistAsync(pendingStateUpdates, pendingDispatches, cancellationToken).ConfigureAwait(false);

        return evaluated;
    }

    private static IReadOnlyList<AlertRuleDefinition> ResolveRulesForChange(
        AlertChange change,
        Dictionary<int, IReadOnlyList<string>> serviceLookup,
        Dictionary<AlertRuleLookupKey, IReadOnlyList<AlertRuleDefinition>> rulesByLookup)
    {
        if (!serviceLookup.TryGetValue(change.LayerId, out var services) || services.Count == 0)
        {
            return rulesByLookup.TryGetValue(new AlertRuleLookupKey(null, change.LayerId), out var fallbackRules)
                ? fallbackRules
                : Array.Empty<AlertRuleDefinition>();
        }

        if (services.Count == 1)
        {
            return rulesByLookup.TryGetValue(new AlertRuleLookupKey(services[0], change.LayerId), out var singleRules)
                ? singleRules
                : Array.Empty<AlertRuleDefinition>();
        }

        var combined = new List<AlertRuleDefinition>();
        var seenRuleIds = new HashSet<long>();
        foreach (var serviceId in services)
        {
            if (!rulesByLookup.TryGetValue(new AlertRuleLookupKey(serviceId, change.LayerId), out var serviceRules))
            {
                continue;
            }

            foreach (var rule in serviceRules)
            {
                if (seenRuleIds.Add(rule.RuleId))
                {
                    combined.Add(rule);
                }
            }
        }

        return combined;
    }

    private async Task<Dictionary<AlertRuleLookupKey, IReadOnlyList<AlertRuleDefinition>>> LoadRulesForChangesAsync(
        IReadOnlyList<AlertChange> changes,
        Dictionary<int, IReadOnlyList<string>> serviceLookup,
        CancellationToken cancellationToken)
    {
        var lookupKeys = changes
            .SelectMany(change =>
            {
                if (serviceLookup.TryGetValue(change.LayerId, out var services) && services.Count > 0)
                {
                    return services.Select(serviceId => new AlertRuleLookupKey(serviceId, change.LayerId));
                }

                return [new AlertRuleLookupKey(null, change.LayerId)];
            })
            .Distinct()
            .ToArray();

        var rules = await _ruleRepository
            .GetActiveRulesAsync(lookupKeys, cancellationToken)
            .ConfigureAwait(false);

        return lookupKeys.ToDictionary(
            static key => key,
            key => rules.TryGetValue(key, out var value) ? value : Array.Empty<AlertRuleDefinition>());
    }

    private async Task<Dictionary<AlertStateLookupKey, AlertStateSnapshot>> LoadStatesForChangesAsync(
        IReadOnlyList<AlertChange> changes,
        Dictionary<int, IReadOnlyList<string>> serviceLookup,
        Dictionary<AlertRuleLookupKey, IReadOnlyList<AlertRuleDefinition>> rulesByLookup,
        CancellationToken cancellationToken)
    {
        var lookupKeys = new HashSet<AlertStateLookupKey>();

        foreach (var change in changes)
        {
            var rules = ResolveRulesForChange(change, serviceLookup, rulesByLookup);
            if (rules.Count == 0)
            {
                continue;
            }

            foreach (var rule in rules)
            {
                if (!rule.IsActive || !_editionPolicy.IsRuleAllowed(rule))
                {
                    continue;
                }

                lookupKeys.Add(new AlertStateLookupKey(rule.RuleId, change.LayerId, change.ObjectId));
            }
        }

        var states = await _stateStore
            .GetManyAsync(lookupKeys.ToArray(), cancellationToken)
            .ConfigureAwait(false);

        return states.ToDictionary();
    }

    private async Task<Dictionary<int, IReadOnlyList<string>>> BuildLayerServiceLookupAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var lookup = new Dictionary<int, List<string>>();

        foreach (var service in snapshot.Graph.Services)
        {
            foreach (var publication in snapshot.PublicationsForService(service.Metadata.Id)
                         .Where(snapshot.IsRoutable))
            {
                var storageLayerId = TryResolveManagedFeatureStorageLayerId(snapshot, publication);
                if (storageLayerId.HasValue)
                {
                    AddServiceName(lookup, storageLayerId.Value, service.Metadata.Name);
                }
            }
        }

        return lookup.ToDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<string>)pair.Value);
    }

    private static int? TryResolveManagedFeatureStorageLayerId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
    {
        var resource = snapshot.ResolveResource(publication);
        if (resource is not null && resource.Type != MetadataV2ObjectType.FeatureDataset)
        {
            return null;
        }

        var binding = snapshot.ResolveStorageBinding(publication);
        if (binding is not null
            && (resource is null || !FeatureStorageMapping.IsServerManagedTable(resource, binding)))
        {
            return null;
        }

        return binding is not null
            ? snapshot.ResolveStorageLayerId(publication)
            : snapshot.ResolveStorageLayerId(publication) ?? publication.LayerIndex;
    }

    private static void AddServiceName(
        Dictionary<int, List<string>> lookup,
        int storageLayerId,
        string serviceName)
    {
        if (!lookup.TryGetValue(storageLayerId, out var serviceNames))
        {
            serviceNames = [];
            lookup[storageLayerId] = serviceNames;
        }

        if (!serviceNames.Contains(serviceName, StringComparer.OrdinalIgnoreCase))
        {
            serviceNames.Add(serviceName);
        }
    }

    private async Task<IReadOnlyDictionary<long, AlertZoneDefinition>> LoadZonesAsync(
        IReadOnlyList<AlertRuleDefinition> rules,
        CancellationToken cancellationToken)
    {
        var zoneIds = rules
            .Where(static rule => rule.ZoneId.HasValue)
            .Select(static rule => rule.ZoneId!.Value)
            .Distinct()
            .ToArray();

        return await _ruleRepository.GetZonesAsync(zoneIds, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Feature?> SelectFeatureAsync(AlertChange change, CancellationToken cancellationToken)
    {
        if (change.Operation == AlertChangeOperation.Delete)
        {
            return null;
        }

        // A rule watches the dataset, not one of its published layers, so only the dataset's own restrictions apply.
        using var wholeResource = LayerDefinitionFilterScope.PushWholeResource();
        if (change.HasCommittedImage && _changeReader is IAlertCommittedSnapshotSource snapshots)
        {
            return await snapshots
                .LoadProjectedSnapshotAsync(change.Generation, change.LayerId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (change.CommittedFeature.HasValue)
        {
            return change.CommittedFeature;
        }

        return await _featureReader.GetAsync(change.LayerId, change.ObjectId, cancellationToken).ConfigureAwait(false);
    }

    private PendingAlertDispatch BoundDispatch(AlertEventEnvelope alertEvent, AlertRuleDefinition rule)
    {
        var channels = GetDeliverableChannels(rule);
        var bounded = AlertPayloadBounds.Fit(alertEvent, channels);
        if (!string.Equals(bounded.PayloadJson, alertEvent.PayloadJson, StringComparison.Ordinal))
        {
            LogPayloadReduced(_logger, rule.RuleId, alertEvent.ObjectId, AlertPayloadBounds.LimitBytes(channels));
        }

        return new PendingAlertDispatch(bounded, channels);
    }

    private async Task<Feature?> GetFeatureAsync(
        int layerId,
        long objectId,
        Dictionary<(int LayerId, long ObjectId), Feature?> featureCache,
        CancellationToken cancellationToken)
    {
        var key = (layerId, objectId);
        if (featureCache.TryGetValue(key, out var cachedFeature))
        {
            return cachedFeature;
        }

        using var wholeResource = LayerDefinitionFilterScope.PushWholeResource();
        var feature = await _featureReader.GetAsync(layerId, objectId, cancellationToken).ConfigureAwait(false);
        featureCache[key] = feature;
        return feature;
    }

    private static AlertZoneDefinition? ResolveZone(
        long? zoneId,
        IReadOnlyDictionary<long, AlertZoneDefinition> zones)
    {
        if (!zoneId.HasValue)
        {
            return null;
        }

        return zones.TryGetValue(zoneId.Value, out var zone) ? zone : null;
    }

    private ImmutableArray<AlertChannelType> GetDeliverableChannels(AlertRuleDefinition rule)
    {
        var builder = ImmutableArray.CreateBuilder<AlertChannelType>(rule.Channels.Length);

        foreach (var channel in rule.Channels.Distinct())
        {
            if (!_editionPolicy.IsChannelAllowed(channel))
            {
                LogChannelSkipped(_logger, rule.RuleId, channel, "edition");
                continue;
            }

            if (!_editionPolicy.IsChannelConfigured(channel))
            {
                LogChannelSkipped(_logger, rule.RuleId, channel, "configuration");
                continue;
            }

            builder.Add(channel);
        }

        return builder.ToImmutable();
    }

    [LoggerMessage(EventId = 9440, Level = LogLevel.Warning, Message = "Skipping alert channel {ChannelType} for rule {RuleId} because it is unavailable under the current {Reason} policy.")]
    private static partial void LogChannelSkipped(ILogger logger, long ruleId, AlertChannelType channelType, string reason);

    [LoggerMessage(EventId = 9441, Level = LogLevel.Warning, Message = "Alert payload for rule {RuleId} object {ObjectId} exceeded the {LimitBytes}-byte channel limit and was reduced before enqueue.")]
    private static partial void LogPayloadReduced(ILogger logger, long ruleId, long objectId, int limitBytes);
}
