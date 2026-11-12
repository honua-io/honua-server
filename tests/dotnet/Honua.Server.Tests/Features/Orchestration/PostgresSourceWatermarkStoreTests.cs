// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Watermark;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Orchestration;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresSourceWatermarkStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task GetAsync_WhenNeverExtracted_ReturnsNull()
    {
        await using var harness = await CreateHarnessAsync();

        (await harness.CreateSourceWatermarkStore().GetAsync(Pipeline(), "src")).Should().BeNull();
    }

    [IntegrationTest]
    public async Task AdvanceAsync_PersistsAndReadsBackOnAnotherNode()
    {
        await using var harness = await CreateHarnessAsync();
        var pipeline = Pipeline();
        var at = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        await harness.CreateSourceWatermarkStore().AdvanceAsync(Mark(pipeline, at, at));

        var stored = await harness.CreateSourceWatermarkStore().GetAsync(pipeline, "src");
        stored!.AsTimestamp().Should().Be(at);
        stored.Kind.Should().Be(WatermarkKind.EditTimestamp);
        stored.UpdatedAt.Should().Be(at);
    }

    [IntegrationTest]
    public async Task AdvanceAsync_EarlierMark_NeverRewindsButRefreshesUpdatedAt()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateSourceWatermarkStore();
        var pipeline = Pipeline();
        var later = new DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.Zero);
        var earlier = new DateTimeOffset(2026, 6, 5, 0, 0, 0, TimeSpan.Zero);
        var touched = new DateTimeOffset(2026, 6, 11, 0, 0, 0, TimeSpan.Zero);
        await store.AdvanceAsync(Mark(pipeline, later, later));

        var effective = await harness.CreateSourceWatermarkStore().AdvanceAsync(Mark(pipeline, earlier, touched));

        effective.AsTimestamp().Should().Be(later);
        effective.UpdatedAt.Should().Be(touched);
        (await store.GetAsync(pipeline, "src"))!.AsTimestamp().Should().Be(later);
    }

    [IntegrationTest]
    public async Task AdvanceAsync_ConcurrentMarks_KeepTheLatest()
    {
        await using var harness = await CreateHarnessAsync();
        var pipeline = Pipeline();
        var start = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(hour =>
            harness.CreateSourceWatermarkStore().AdvanceAsync(Mark(pipeline, start.AddHours(hour), start))));

        (await harness.CreateSourceWatermarkStore().GetAsync(pipeline, "src"))!.AsTimestamp().Should().Be(start.AddHours(7));
    }

    [IntegrationTest]
    public async Task ClearAsync_RemovesWatermark_NextPullIsFullScan()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateSourceWatermarkStore();
        var pipeline = Pipeline();
        var at = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await store.AdvanceAsync(Mark(pipeline, at, at));

        await store.ClearAsync(pipeline, "src");

        (await store.GetAsync(pipeline, "src")).Should().BeNull();
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresSourceWatermarkStoreTests));

    private static string Pipeline() => $"wf-{Guid.NewGuid():N}";

    private static SourceWatermark Mark(string pipeline, DateTimeOffset at, DateTimeOffset updated) => new()
    {
        PipelineId = pipeline,
        SourceId = "src",
        Kind = WatermarkKind.EditTimestamp,
        Value = SourceWatermark.Encode(at),
        UpdatedAt = updated
    };
}
