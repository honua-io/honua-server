// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Monitoring;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.ErrorHandling)]
public sealed class SharedRecentServerEventWriterTests
{
    [UnitTest]
    public async Task FlushOnceAsync_PersistsErrorsAndSlowQueriesToSharedStore()
    {
        var store = Substitute.For<IRecentServerObservabilityStore>();
        var services = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        using var writer = new SharedRecentServerEventWriter(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SharedRecentServerEventWriter>.Instance);
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 10 }))
        {
            OnRecorded = writer.EnqueueError,
        };

        RecordSampleError(buffer);
        writer.Record(BuildSampleSlowQuery());
        await writer.FlushOnceAsync(CancellationToken.None);

        await AssertFlushedAsync(store);
    }

    private static void RecordSampleError(RecentErrorBuffer buffer)
    {
        using var activity = new Activity("test-request").Start();
        activity.SetTag("honua.protocol", "FeatureServer");
        activity.SetTag("honua.operation", "query");
        activity.SetTag("honua.service.id", "parcels");
        activity.SetTag("honua.layer.id", "7");

        var context = new DefaultHttpContext { TraceIdentifier = "trace-shared-1" };
        context.Request.Path = "/rest/services/parcels/FeatureServer/7/query";
        buffer.Record(context, new StandardErrorResponse(500, "Internal Server Error", "boom")
        {
            ExceptionType = typeof(InvalidOperationException),
        });
    }

    private static SlowDatabaseQueryRecord BuildSampleSlowQuery()
        => new()
        {
            RecordedAt = DateTimeOffset.UtcNow,
            InstanceId = "server-a",
            QueryType = "select_raw_geojson",
            DurationMs = 1234,
            RowCount = 10,
            Protocol = "FeatureServer",
            Service = "parcels",
            LayerIds = ["7"],
        };

    private static async Task AssertFlushedAsync(IRecentServerObservabilityStore store)
    {
        await store.Received(1).AppendErrorsAsync(
            Arg.Is<IReadOnlyList<RecentServerErrorRecord>>(list =>
                list.Count == 1
                && list[0].Protocol == "FeatureServer"
                && list[0].Operation == "query"
                && list[0].Service == "parcels"
                && list[0].LayerIds.SequenceEqual(new[] { "7" })
                && list[0].ExceptionType == typeof(InvalidOperationException).FullName),
            Arg.Any<CancellationToken>());
        await store.Received(1).AppendSlowQueriesAsync(
            Arg.Is<IReadOnlyList<SlowDatabaseQueryRecord>>(list =>
                list.Count == 1
                && list[0].Service == "parcels"
                && list[0].LayerIds.SequenceEqual(new[] { "7" })),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ReadRecentErrorsAsync_MergesRemoteErrorsAndFallsBackOnStoreFailure()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 5 }));
        var remoteTime = DateTimeOffset.UtcNow;
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(5, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RecentServerErrorRecord>>(
            [
                new RecentServerErrorRecord
                {
                    RecordedAt = remoteTime,
                    InstanceId = "server-b",
                    CorrelationId = "remote-trace",
                    Path = "/api/v1/layers",
                    StatusCode = 500,
                    Message = "remote failure",
                    Protocol = "OgcFeatures",
                    Service = "roads",
                    LayerIds = ["3"],
                },
            ]));

        var errors = await SharedRecentServerEventWriter.ReadRecentErrorsAsync(buffer, store, CancellationToken.None);
        errors.Should().ContainSingle().Which.CorrelationId.Should().Be("remote-trace");
        errors[0].InstanceId.Should().Be("server-b");

        store.ListRecentErrorsAsync(5, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<RecentServerErrorRecord>>(new InvalidOperationException("db down")));
        var fallback = await SharedRecentServerEventWriter.ReadRecentErrorsAsync(buffer, store, CancellationToken.None);
        fallback.Should().BeEmpty();
    }
}
