// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageAuditSinkExporterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task ExportToAuditSinks_TurnedOn_SendsEachStoredSampleWithItsCallerAndOutcome()
    {
        var sink = new CapturingSink(AuditSinkResult.Success());
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [sink] });
        var refused = Sample("parcels") with { StatusCode = 403, CallerId = "key-7", CallerType = AuditActorType.ApiKey };
        await usage.Exporter.StartAsync(CancellationToken.None);
        usage.Recorder.Record(refused);

        await usage.Recorder.FlushAsync(CancellationToken.None);
        await usage.Exporter.StopAsync(CancellationToken.None);

        var sent = sink.Received.Should().ContainSingle().Subject;
        sent.Action.Should().Be("layer.usage.sample");
        sent.ResourceType.Should().Be("layer");
        sent.ResourceId.Should().Be("parcels");
        sent.Actor.Should().Be("key-7");
        sent.ActorType.Should().Be(AuditActorType.ApiKey);
        sent.Outcome.Should().Be(AuditOutcome.Denied);
        sent.CorrelationId.Should().Be(refused.SampleId.ToString("D"));
        JsonSerializer.Deserialize(sent.Details!, LayerUsageJsonContext.Default.LayerUsageRecord)!
            .Should().BeEquivalentTo(refused);
    }

    [UnitTest]
    public async Task ExportToAuditSinks_OneDestinationHangs_StillSendsToTheOthersAndStopsInTime()
    {
        var healthy = new CapturingSink(AuditSinkResult.Success());
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [new HangingSink(), healthy] });
        usage.Exporter.ShutdownDrainLimit = TimeSpan.FromSeconds(1);
        await usage.Exporter.StartAsync(CancellationToken.None);
        for (var flush = 0; flush < 3; flush++)
        {
            usage.Recorder.Record(Sample("parcels"));
            await usage.Recorder.FlushAsync(CancellationToken.None);
        }

        await healthy.WaitForEventsAsync(3);
        await usage.Exporter.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        healthy.Received.Should().HaveCount(3);
    }

    [UnitTest]
    public async Task ExportToAuditSinks_DestinationIgnoresCancellation_StillStopsInTime()
    {
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [new UncancellableSink()] });
        usage.Exporter.ShutdownDrainLimit = TimeSpan.FromSeconds(1);
        await usage.Exporter.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));
        await usage.Recorder.FlushAsync(CancellationToken.None);

        var stopping = () => usage.Exporter.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await stopping.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task ExportToAuditSinks_LeftOff_SendsNothing()
    {
        var sink = new CapturingSink(AuditSinkResult.Success());
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, new LayerUsageBackends { Sinks = [sink] });
        await usage.Exporter.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));

        await usage.Recorder.FlushAsync(CancellationToken.None);
        await usage.Exporter.StopAsync(CancellationToken.None);

        sink.Received.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ExportToAuditSinks_DestinationRefuses_KeepsTheStoredSampleAndHoldsNothingInMemory()
    {
        var sink = new CapturingSink(AuditSinkResult.PermanentFailure("refused"));
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [sink] });
        await usage.Exporter.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));

        await usage.Recorder.FlushAsync(CancellationToken.None);
        await usage.Exporter.StopAsync(CancellationToken.None);

        sink.Received.Should().ContainSingle();
        (await usage.ReadStoredAsync()).Should().ContainSingle();
        (await usage.DeadLetters.ListAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [UnitTest]
    public async Task StopAsync_AfterDispose_DoesNotThrow()
    {
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [new HangingSink()] });
        await usage.Exporter.StartAsync(CancellationToken.None);
        usage.Exporter.Enqueue([Sample("parcels")]);
        usage.Exporter.Dispose();

        var stopping = () => usage.Exporter.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await stopping.Should().NotThrowAsync();
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StopAsync_BatchesStillQueued_SendsEachOnceBeforeItEnds(int stopCalls)
    {
        var sink = new GatedSink();
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [sink] });
        usage.Exporter.ShutdownDrainLimit = TimeSpan.FromMinutes(1);
        await usage.Exporter.StartAsync(CancellationToken.None);
        string[] layers = ["parcels", "roads", "rivers"];
        Array.ForEach(layers, layer => usage.Exporter.Enqueue([Sample(layer)]));

        Task[] stops = [.. Enumerable.Range(0, stopCalls).Select(_ => usage.Exporter.StopAsync(CancellationToken.None))];
        sink.Open();
        await Task.WhenAll(stops).WaitAsync(TimeSpan.FromSeconds(30));

        sink.Received.Select(static sent => sent.ResourceId).Should().Equal(layers);
    }

    [UnitTest]
    public async Task StopAsync_CalledAgainDuringTheDrain_KeepsTheFirstLimit()
    {
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions { ExportToAuditSinks = true }, Now, new LayerUsageBackends { Sinks = [new HangingSink()] });
        await usage.Exporter.StartAsync(CancellationToken.None);
        usage.Exporter.Enqueue([Sample("parcels")]);
        usage.Exporter.ShutdownDrainLimit = TimeSpan.FromSeconds(1);
        var firstStop = usage.Exporter.StopAsync(CancellationToken.None);
        usage.Exporter.ShutdownDrainLimit = TimeSpan.FromMinutes(10);

        var stopping = () => Task.WhenAll(firstStop, usage.Exporter.StopAsync(CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(30));

        await stopping.Should().NotThrowAsync();
    }

    private static LayerUsageRecord Sample(string layerId) => LayerUsageHarness.Sample(Now, layerId);

    private sealed class CapturingSink(AuditSinkResult result) : IAuditSink
    {
        private int _receivedCount;

        public List<AuditEvent> Received { get; } = [];

        public string SinkType => "capture";

        public async Task WaitForEventsAsync(int count)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Volatile.Read(ref _receivedCount) < count)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
            }
        }

        public string? Region => null;

        public Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
        {
            Received.AddRange(events);
            Interlocked.Add(ref _receivedCount, events.Count);
            return Task.FromResult(result);
        }
    }

    private sealed class UncancellableSink : IAuditSink
    {
        public string SinkType => "uncancellable";

        public string? Region => null;

        public Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
            => new TaskCompletionSource<AuditSinkResult>().Task;
    }

    private sealed class GatedSink : IAuditSink
    {
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<AuditEvent> Received { get; } = [];

        public string SinkType => "gated";

        public string? Region => null;

        public void Open() => _opened.SetResult();

        public async Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
        {
            await _opened.Task.WaitAsync(ct);
            Received.AddRange(events);
            return AuditSinkResult.Success();
        }
    }

    private sealed class HangingSink : IAuditSink
    {
        public string SinkType => "hanging";

        public string? Region => null;

        public async Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return AuditSinkResult.Success();
        }
    }
}
