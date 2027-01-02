// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerStatisticsBudgetTests
{
    private static readonly RasterStatistics[] Sample =
    [
        new() { Band = 1, MinValue = 0, MaxValue = 255, MeanValue = 128, StandardDeviation = 10 }
    ];

    [UnitTest]
    public async Task ResolveAsync_AllocationRejected_UsesFallbackAndDisposesCompletedScope()
    {
        var budgetExceeded = false;
        ScopeLifetime? lifetime = null;
        using var services = new ServiceCollection().AddScoped<ScopeLifetime>().BuildServiceProvider();
        var result = await ImageServerStatisticsBudget.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            $"test:{Guid.NewGuid()}", schemaName: null,
            (provider, _) =>
            {
                lifetime = provider.GetRequiredService<ScopeLifetime>();
                return Task.FromException<RasterStatistics[]>(new RasterStatisticsBudgetExceededException(16_777_216));
            },
            onBudgetExceeded: () => budgetExceeded = true,
            budget: TimeSpan.FromSeconds(5), CancellationToken.None);

        result.Should().BeEmpty();
        budgetExceeded.Should().BeTrue();
        lifetime.Should().NotBeNull();
        await lifetime!.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [UnitTest]
    public async Task ResolveAsync_UnrelatedProviderFailure_IsNotPromotedToBudgetFallback()
    {
        var budgetExceeded = false;
        using var services = new ServiceCollection().BuildServiceProvider();
        var operation = () => ImageServerStatisticsBudget.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            $"test:{Guid.NewGuid()}", schemaName: null,
            (_, _) => Task.FromException<RasterStatistics[]>(new InvalidOperationException("provider fault")),
            onBudgetExceeded: () => budgetExceeded = true,
            budget: TimeSpan.FromSeconds(5), CancellationToken.None);

        await operation.Should().ThrowAsync<InvalidOperationException>().WithMessage("provider fault");
        budgetExceeded.Should().BeFalse();
    }

    [UnitTest]
    public async Task ResolveAsync_OperationCompletesWithinBudget_ReturnsComputedStatistics()
    {
        var budgetExceeded = false;
        using var services = new ServiceCollection().BuildServiceProvider();

        var result = await ImageServerStatisticsBudget.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            $"test:{Guid.NewGuid()}",
            schemaName: null,
            (_, _) => Task.FromResult(Sample),
            onBudgetExceeded: () => budgetExceeded = true,
            budget: TimeSpan.FromSeconds(5),
            CancellationToken.None);

        result.Should().BeSameAs(Sample);
        budgetExceeded.Should().BeFalse();
    }

    [UnitTest]
    public async Task ResolveAsync_OperationExceedsBudget_ReturnsEmptyWithoutCancellingBackfill()
    {
        var budgetExceeded = false;
        var backfill = new TaskCompletionSource<RasterStatistics[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeStarted = new TaskCompletionSource<ScopeLifetime>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken operationToken = default;
        using var services = new ServiceCollection()
            .AddScoped<ScopeLifetime>()
            .BuildServiceProvider();

        var result = await ImageServerStatisticsBudget.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            $"test:{Guid.NewGuid()}",
            schemaName: null,
            (provider, ct) =>
            {
                operationToken = ct;
                scopeStarted.SetResult(provider.GetRequiredService<ScopeLifetime>());
                return backfill.Task;
            },
            onBudgetExceeded: () => budgetExceeded = true,
            budget: TimeSpan.FromMilliseconds(50),
            CancellationToken.None);

        result.Should().BeEmpty();
        budgetExceeded.Should().BeTrue();
        operationToken.Should().Be(CancellationToken.None);
        backfill.Task.IsCompleted.Should().BeFalse("the persistence backfill must outlive the response budget");
        var scopeLifetime = await scopeStarted.Task;
        scopeLifetime.Disposed.Task.IsCompleted.Should().BeFalse(
            "the background scope must retain its database admission until the backfill finishes");

        backfill.SetResult(Sample);
        (await backfill.Task).Should().BeSameAs(Sample);
        await scopeLifetime.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [UnitTest]
    public async Task ResolveAsync_RequestAborted_PropagatesCancellationWithoutInvokingCallback()
    {
        var budgetExceeded = false;
        var backfill = new TaskCompletionSource<RasterStatistics[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeStarted = new TaskCompletionSource<ScopeLifetime>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var requestCts = new CancellationTokenSource();
        using var services = new ServiceCollection()
            .AddScoped<ScopeLifetime>()
            .BuildServiceProvider();
        await requestCts.CancelAsync();

        var act = () => ImageServerStatisticsBudget.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            $"test:{Guid.NewGuid()}",
            schemaName: null,
            (provider, _) =>
            {
                scopeStarted.SetResult(provider.GetRequiredService<ScopeLifetime>());
                return backfill.Task;
            },
            onBudgetExceeded: () => budgetExceeded = true,
            budget: TimeSpan.FromSeconds(5),
            requestCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        budgetExceeded.Should().BeFalse();
        var scopeLifetime = await scopeStarted.Task;
        scopeLifetime.Disposed.Task.IsCompleted.Should().BeFalse(
            "request cancellation must not release admission while the backfill is still running");

        backfill.SetResult(Sample);
        (await backfill.Task).Should().BeSameAs(Sample);
        await scopeLifetime.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [UnitTest]
    public async Task ResolveAsync_ConcurrentSameKey_StartsOneOwnedBackfill()
    {
        var operationKey = $"test:{Guid.NewGuid()}";
        var backfill = new TaskCompletionSource<RasterStatistics[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationCount = 0;
        var scopeStarted = new TaskCompletionSource<ScopeLifetime>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = new ServiceCollection()
            .AddScoped<ScopeLifetime>()
            .BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();

        Task<RasterStatistics[]> Resolve() => ImageServerStatisticsBudget.ResolveAsync(
            scopeFactory,
            operationKey,
            schemaName: null,
            (provider, _) =>
            {
                Interlocked.Increment(ref operationCount);
                scopeStarted.TrySetResult(provider.GetRequiredService<ScopeLifetime>());
                started.TrySetResult(true);
                return backfill.Task;
            },
            onBudgetExceeded: () => { },
            budget: TimeSpan.FromMilliseconds(100),
            CancellationToken.None);

        var first = Resolve();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Resolve();
        var results = await Task.WhenAll(first, second);

        results.Should().OnlyContain(result => result.Length == 0);
        operationCount.Should().Be(1, "waiters for one mosaic must share its owned backfill");

        backfill.SetResult(Sample);
        (await backfill.Task).Should().BeSameAs(Sample);
        await (await scopeStarted.Task).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [UnitTest]
    public async Task ResolveAsync_OwnedScopeRestoresSchemaAndPartitionsKey()
    {
        const string schemaName = "tenant_alpha";
        using var services = new ServiceCollection()
            .AddScoped<SchemaContext>()
            .AddScoped<ISchemaContext>(provider => provider.GetRequiredService<SchemaContext>())
            .BuildServiceProvider();

        string? observedSchema = null;
        var key = ImageServerStatisticsBudget.CreateStatisticsOperationKey(
            schemaName, 7, [101, 102], RasterMergeStrategy.Newest);
        var otherTenantKey = ImageServerStatisticsBudget.CreateStatisticsOperationKey(
            "tenant_beta", 7, [101, 102], RasterMergeStrategy.Newest);

        var result = await ImageServerStatisticsBudget.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(),
            key,
            schemaName,
            (provider, _) =>
            {
                observedSchema = provider.GetRequiredService<ISchemaContext>().CurrentSchema;
                return Task.FromResult(Sample);
            },
            onBudgetExceeded: () => { },
            budget: TimeSpan.FromSeconds(5),
            CancellationToken.None);

        result.Should().BeSameAs(Sample);
        observedSchema.Should().Be(schemaName);
        key.Should().NotBe(otherTenantKey);
    }

    [UnitTest]
    public async Task ResolveCancellableAsync_OperationExceedsBudget_CancelsNonPersistedWork()
    {
        var budgetExceeded = false;
        var cancellationObserved = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var result = await ImageServerStatisticsBudget.ResolveCancellableAsync<RasterStatistics>(
            async ct =>
            {
                // Observe cancellation from the delay itself rather than from a Register
                // callback disposed as this lambda unwinds. Callbacks run LIFO, so Task.Delay's
                // own registration -- made after the one here -- runs first, resumes this method,
                // and disposes a `using` registration while Cancel() is still walking toward it.
                // The callback registered here then never runs and the TCS is never set, which
                // fails the wait below with a TimeoutException on an unlucky interleaving. The
                // catch observes the same fact (the token was cancelled) without depending on
                // callback ordering or on which thread resumes the continuation.
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved.TrySetResult(true);
                    throw;
                }

                return Sample;
            },
            onBudgetExceeded: () => budgetExceeded = true,
            budget: TimeSpan.FromMilliseconds(50),
            CancellationToken.None);

        result.Should().BeEmpty();
        budgetExceeded.Should().BeTrue();
        (await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    private sealed class ScopeLifetime : IDisposable
    {
        public ScopeLifetime()
        {
        }

        public TaskCompletionSource<bool> Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() => Disposed.TrySetResult(true);
    }

    [UnitTest]
    public void MarkResponseIncomplete_WhenInvoked_ForbidsCachingAndLogsTheOverrun()
    {
        var context = new DefaultHttpContext();
        var logger = new RecordingLogger();

        ImageServerStatisticsBudget.MarkResponseIncomplete(context.Response, logger, layerId: 7)();

        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.EventId == 5854);
    }

    [UnitTest]
    public async Task ReadHistogramsAsync_WhenBudgetExpires_ReportsTheEmptyHistogramsAsIncomplete()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetHistogramsAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<RasterHistogram[]>(new TimeoutException()));
        var handler = new ImageServerRasterMetadataHandler(
            Substitute.For<IMetadataV2GraphProvider>(), rasterStore, NullLogger<ImageServerRasterMetadataHandler>.Instance);
        var context = new DefaultHttpContext();
        var logger = new RecordingLogger();

        var histograms = await handler.ReadHistogramsAsync(
            new HistogramReadRequest
            {
                LayerId = 7,
                Rasters = [new RasterInfo { Id = 1, LayerId = 7, Name = "raster", Width = 1, Height = 1, BandCount = 1, PixelType = "8BUI", CreatedAt = DateTimeOffset.UnixEpoch }],
                MergeStrategy = RasterMergeStrategy.Newest,
                OnBudgetExceeded = ImageServerStatisticsBudget.MarkResponseIncomplete(context.Response, logger, layerId: 7),
            },
            CancellationToken.None);

        histograms.Should().BeEmpty();
        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        logger.Entries.Should().ContainSingle(entry => entry.EventId == 5854);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, int EventId)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId.Id));
    }
}
