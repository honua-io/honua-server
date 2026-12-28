// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class RemoteSourceStreamingTests
{
    private sealed class StreamingTestSource(string sourceId, IReadOnlyList<DagSourceFeature> features) : IDagFeatureSource
    {
        public string SourceId { get; } = sourceId;

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var feature in features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return feature;
                await Task.Yield();
            }
        }
    }

    private sealed class InterruptingSource(string sourceId, int triggerAt) : IDagFeatureSource
    {
        public string SourceId { get; } = sourceId;
        public int Emitted { get; private set; }
        public Action? OnYield { get; set; }

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < triggerAt + 10; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Emitted++;
                OnYield?.Invoke();
                yield return new DagSourceFeature
                {
                    GeometryGeoJson = """{"type":"Point","coordinates":[1,2]}""",
                    Srid = 4326,
                    Attributes = new Dictionary<string, object?> { ["blob"] = new string('x', 800), ["i"] = i },
                };
                await Task.Yield();
            }
        }
    }
}
