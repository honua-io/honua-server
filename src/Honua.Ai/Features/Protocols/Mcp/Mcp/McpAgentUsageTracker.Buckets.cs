// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Ai.Protocols.Mcp;

internal sealed partial class McpAgentUsageTracker
{
    private sealed class MinuteAggregate
    {
        public long Requests { get; set; }
        public long Refusals { get; set; }
        public long AuthRefusals { get; set; }
        public long CapabilityRefusals { get; set; }
        public long Bytes { get; set; }
        public List<string> Intents { get; } = [];

        public void Add(BucketUpdate update, int maxIntents)
        {
            Requests++;
            Bytes += update.Bytes;
            if (update.Refusal != McpAgentRefusalClass.None)
            {
                Refusals++;
            }

            if (update.Refusal == McpAgentRefusalClass.Auth)
            {
                AuthRefusals++;
            }
            else if (update.Refusal == McpAgentRefusalClass.Capability)
            {
                CapabilityRefusals++;
            }

            if (update.Intent is not null && Intents.Count < maxIntents)
            {
                Intents.Add(update.Intent);
            }
        }
    }

    private sealed class BucketState
    {
        private readonly Dictionary<long, MinuteAggregate> _minutes = [];

        public void Add(BucketUpdate update, long retentionCutoffMinute, int maxIntents)
        {
            Prune(retentionCutoffMinute);
            if (!_minutes.TryGetValue(update.Minute, out var aggregate))
            {
                aggregate = new MinuteAggregate();
                _minutes[update.Minute] = aggregate;
            }

            aggregate.Add(update, maxIntents);
        }

        public bool Prune(long retentionCutoffMinute)
        {
            var expired = _minutes.Keys.Where(minute => minute < retentionCutoffMinute).ToArray();
            foreach (var minute in expired)
            {
                _minutes.Remove(minute);
            }

            return _minutes.Count == 0;
        }

        public McpAgentLayerUsageSummary? Summarize(BucketKey key, long cutoffMinute, int maxIntents)
        {
            var matching = _minutes
                .Where(pair => pair.Key >= cutoffMinute)
                .OrderByDescending(pair => pair.Key)
                .Select(pair => pair.Value)
                .ToArray();
            if (matching.Length == 0)
            {
                return null;
            }

            return new McpAgentLayerUsageSummary
            {
                LayerKey = key.LayerKey,
                ToolName = key.ToolName,
                ProtocolFamily = key.ProtocolFamily,
                Requests = matching.Sum(item => item.Requests),
                Refusals = matching.Sum(item => item.Refusals),
                AuthRefusals = matching.Sum(item => item.AuthRefusals),
                CapabilityRefusals = matching.Sum(item => item.CapabilityRefusals),
                BytesReturned = matching.Sum(item => item.Bytes),
                IntentSamples = matching.SelectMany(item => item.Intents).Take(maxIntents).ToArray(),
            };
        }
    }
}
