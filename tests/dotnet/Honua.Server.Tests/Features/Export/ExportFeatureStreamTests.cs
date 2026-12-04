// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Io.Export;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Export;

[Protocol(TestProtocols.Admin)]
public sealed class ExportFeatureStreamTests
{
    [UnitTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task ReadFirstRow_ExportFailsBeforeReadingTheRest_ReleasesTheSourceReader()
    {
        var source = new TrackedSource();

        var features = await ExportFeatureStream.ReadFirstRowAsync(source.ReadAsync(), CancellationToken.None);

        // The export abandons the stream without enumerating it, as a writer that fails to start does.
        if (features is IAsyncDisposable abandoned)
        {
            await abandoned.DisposeAsync();
        }

        source.Released.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task ReadFirstRow_Enumerated_YieldsEveryRowOnce()
    {
        var source = new TrackedSource();

        var features = await ExportFeatureStream.ReadFirstRowAsync(source.ReadAsync(), CancellationToken.None);
        var ids = new List<long>();
        await foreach (var feature in features)
        {
            ids.Add(feature.Id);
        }

        ids.Should().Equal(1, 2);
    }

    private sealed class TrackedSource
    {
        public bool Released { get; private set; }

        public async IAsyncEnumerable<Feature> ReadAsync()
        {
            try
            {
                foreach (var id in new long[] { 1, 2 })
                {
                    await Task.Yield();
                    yield return new Feature { Id = id, Geometry = null, Attributes = ImmutableDictionary<string, object?>.Empty };
                }
            }
            finally
            {
                Released = true;
            }
        }
    }
}
