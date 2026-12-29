// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Plugins.Abstractions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;

namespace Honua.Plugins.Tests;

public sealed class AuditFixPlatform_PluginsTests
{
    private static ServiceProvider BuildProvider(
        HonuaEdition edition,
        Action<IHonuaPluginBuilder>? configure,
        bool enabled = true,
        Action<IServiceCollection>? extraServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(edition));
        services.AddSingleton<IAuditLog, NullAuditLog>();
        extraServices?.Invoke(services);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Plugins:Enabled"] = enabled ? "true" : "false",
            })
            .Build();

        services.AddHonuaPlugins(config, configure);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task AI01_PluginEditPipeline_SharesCircuitBreakerAcrossScopes()
    {
        AlwaysFailingAfterHookPlugin.InvocationCount = 0;
        using var provider = BuildProvider(HonuaEdition.Enterprise, p => p.Add<AlwaysFailingAfterHookPlugin>());

        var context = TestData.Context(TestData.Create(TestData.Transformer(120, id: 1)));

        // Trigger the breaker threshold (5 failures) across 5 separate DI scopes (simulating 5 HTTP requests).
        for (var i = 0; i < PluginCircuitBreaker.DefaultFailureThreshold; i++)
        {
            using var scope = provider.CreateScope();
            var pipeline = scope.ServiceProvider.GetRequiredService<IPluginEditPipeline>();
            await pipeline.RunAfterHooksAsync(context, CancellationToken.None);
        }

        AlwaysFailingAfterHookPlugin.InvocationCount.Should().Be(PluginCircuitBreaker.DefaultFailureThreshold);

        // 6th request in a brand-new scope must see the open circuit breaker and skip invoking the hook.
        using (var sixthScope = provider.CreateScope())
        {
            var pipeline = sixthScope.ServiceProvider.GetRequiredService<IPluginEditPipeline>();
            await pipeline.RunAfterHooksAsync(context, CancellationToken.None);
        }

        AlwaysFailingAfterHookPlugin.InvocationCount.Should().Be(
            PluginCircuitBreaker.DefaultFailureThreshold,
            "the circuit breaker must persist across scoped IPluginEditPipeline instances");
    }

    [Fact]
    public void AI06_DataStorePlugin_HonorsKillSwitchLicenseAndCannotShadowPostgis()
    {
        // Kill switch: Plugins:Enabled = false
        using (var disabledProvider = BuildProvider(HonuaEdition.Enterprise, p => p.Add<ReadOnlyVectorSourcePlugin>(), enabled: false))
        {
            var providers = disabledProvider.GetServices<IFeatureDataProvider>().ToArray();
            providers.Should().OnlyContain(p => p.Capabilities.SupportsReadPolicyEnforcement);
            var registry = new FeatureDataProviderRegistry(providers);
            registry.TryGetProvider(ReadOnlyVectorSourcePlugin.Name, out _).Should().BeFalse();
        }

        // License gate: Community edition (unlicensed for plugin.sdk)
        using (var unlicensedProvider = BuildProvider(HonuaEdition.Community, p => p.Add<ReadOnlyVectorSourcePlugin>(), enabled: true))
        {
            var providers = unlicensedProvider.GetServices<IFeatureDataProvider>().ToArray();
            providers.Should().OnlyContain(p => p.Capabilities.SupportsReadPolicyEnforcement);
            var registry = new FeatureDataProviderRegistry(providers);
            registry.TryGetProvider(ReadOnlyVectorSourcePlugin.Name, out _).Should().BeFalse();
        }

        // Built-in shadowing protection: plugin claiming "postgis" or normalized alias ("pgsql", "post_gis")
        // must never overwrite real built-in postgis provider.
        var builtInPostgis = Substitute.For<IFeatureDataProvider>();
        builtInPostgis.ProviderName.Returns(DataProviderNames.Postgis);
        using (var shadowProvider = BuildProvider(
                   HonuaEdition.Enterprise,
                   p => p.Add<ShadowPostgisDataStorePlugin>().Add<ShadowPgsqlAliasDataStorePlugin>(),
                   enabled: true,
                   extraServices: s => s.AddSingleton<IFeatureDataProvider>(builtInPostgis)))
        {
            var registry = new FeatureDataProviderRegistry(shadowProvider.GetServices<IFeatureDataProvider>());
            registry.TryGetProvider(DataProviderNames.Postgis, out var resolved).Should().BeTrue();
            resolved.Should().BeSameAs(builtInPostgis);
            registry.TryGetProvider("pgsql", out var aliasResolved).Should().BeTrue();
            aliasResolved.Should().BeSameAs(builtInPostgis);
        }
    }

    [Fact]
    public async Task AI08_PluginBackgroundServiceHost_DoesNotCancelRunnersWhenStartupTokenCancels()
    {
        StartupLifetimeProbeBackgroundPlugin.Reset();
        using var provider = BuildProvider(HonuaEdition.Enterprise, p => p.Add<StartupLifetimeProbeBackgroundPlugin>());

        var host = provider.GetServices<IHostedService>().OfType<PluginBackgroundServiceHost>().Single();
        using var startupCts = new CancellationTokenSource();

        await host.StartAsync(startupCts.Token);
        await StartupLifetimeProbeBackgroundPlugin.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Cancelling the StartAsync startup timeout token after startup must NOT cancel the running background service.
        await startupCts.CancelAsync();
        await Task.Delay(50);

        StartupLifetimeProbeBackgroundPlugin.ObservedCancellation.Should().BeFalse(
            "cancelling the StartAsync startup token must not cancel long-running background plugin services");

        // Only StopAsync should cancel the background service.
        await host.StopAsync(CancellationToken.None);
        StartupLifetimeProbeBackgroundPlugin.ObservedCancellation.Should().BeTrue();
    }

    [Fact]
    public void DataStorePlugin_IsLazyWhenDisabledOrUnlicensed_AndStopsServingOnRuntimeExpiry()
    {
        CountingDataStorePlugin.ConstructorCalls = 0;
        using (var disabled = BuildProvider(HonuaEdition.Enterprise, p => p.Add<CountingDataStorePlugin>(), enabled: false))
        {
            var registry = new FeatureDataProviderRegistry(disabled.GetServices<IFeatureDataProvider>());
            registry.TryGetProvider(CountingDataStorePlugin.Name, out _).Should().BeFalse();
            CountingDataStorePlugin.ConstructorCalls.Should().Be(0);
        }

        var license = new MutableLicenseEntitlementService(HonuaEdition.Enterprise);
        using var active = BuildProvider(
            HonuaEdition.Enterprise,
            p => p.Add<CountingDataStorePlugin>(),
            enabled: true,
            extraServices: s => s.AddSingleton<ILicenseEntitlementService>(license));
        var activeRegistry = new FeatureDataProviderRegistry(active.GetServices<IFeatureDataProvider>());
        activeRegistry.TryGetProvider(CountingDataStorePlugin.Name, out var resolved).Should().BeTrue();
        resolved.Reader.Should().NotBeNull();
        CountingDataStorePlugin.ConstructorCalls.Should().Be(1);

        license.SetEdition(HonuaEdition.Community);
        FluentActions.Invoking(() => resolved.Reader).Should().Throw<InvalidOperationException>();
        resolved.Writer.Should().BeNull();
    }

    [Fact]
    public async Task PluginBackgroundServiceHost_LicenseOperationCancellation_StopsRunningPlugins()
    {
        StartupLifetimeProbeBackgroundPlugin.Reset();
        using var policy = new TestLicenseOperationPolicy();
        using var provider = BuildProvider(
            HonuaEdition.Enterprise,
            p => p.Add<StartupLifetimeProbeBackgroundPlugin>(),
            extraServices: s => s.AddSingleton<ILicenseOperationPolicy>(policy));
        var host = provider.GetServices<IHostedService>().OfType<PluginBackgroundServiceHost>().Single();

        await host.StartAsync(CancellationToken.None);
        await StartupLifetimeProbeBackgroundPlugin.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        policy.BlockOperations();
        await Task.Delay(50);

        StartupLifetimeProbeBackgroundPlugin.ObservedCancellation.Should().BeTrue();
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PluginEditPipeline_SlowAfterHookTimeout_TripsBreakerWithoutStarvingSiblingHook()
    {
        var slow = new SlowAfterHookPlugin();
        var healthy = new HealthyAfterHookPlugin();
        var audit = new RecordingAuditLog();
        var state = new PluginEditPipelineState { AfterHookTimeout = TimeSpan.FromMilliseconds(40) };
        var pipeline = new PluginEditPipeline(
            [], [], [slow, healthy],
            new TestLicenseEntitlementService(HonuaEdition.Enterprise),
            audit,
            Microsoft.Extensions.Options.Options.Create(new PluginOptions { Enabled = true }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginEditPipeline>.Instance,
            state);
        var context = TestData.Context(TestData.Create(TestData.Transformer(100, id: 1)));

        for (var i = 0; i < PluginCircuitBreaker.DefaultFailureThreshold + 1; i++)
        {
            await pipeline.RunAfterHooksAsync(context, CancellationToken.None);
        }

        slow.Attempts.Should().Be(PluginCircuitBreaker.DefaultFailureThreshold);
        healthy.Attempts.Should().Be(PluginCircuitBreaker.DefaultFailureThreshold + 1);
        audit.Events.Should().Contain(e => e.Action == "plugin.autodisabled" && e.ResourceId == "aaa-slow-after-hook");
    }

    [Plugin("test.always-failing-after-hook", "1.0.0")]
    private sealed class AlwaysFailingAfterHookPlugin : IEditHook
    {
        public static int InvocationCount;

        public ValueTask<EditHookResult> OnBeforeEditAsync(EditHookContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(EditHookResult.Continue());

        public ValueTask OnAfterEditAsync(EditHookContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref InvocationCount);
            throw new InvalidOperationException("Boom");
        }
    }

    [Plugin("test.shadow-postgis", "1.0.0", Capabilities = PluginCapability.DataStore)]
    private sealed class ShadowPostgisDataStorePlugin : IFeatureDataProvider
    {
        public string ProviderName => DataProviderNames.Postgis;

        public FeatureProviderCapabilities Capabilities => new();

        public IFeatureReader Reader => Substitute.For<IFeatureReader>();

        public IFeatureWriter? Writer => null;
    }

    [Plugin("test.shadow-pgsql-alias", "1.0.0", Capabilities = PluginCapability.DataStore)]
    private sealed class ShadowPgsqlAliasDataStorePlugin : IFeatureDataProvider
    {
        public string ProviderName => "pgsql";

        public FeatureProviderCapabilities Capabilities => new();

        public IFeatureReader Reader => Substitute.For<IFeatureReader>();

        public IFeatureWriter? Writer => null;
    }

    [Plugin("test.startup-lifetime-bg", "1.0.0", Capabilities = PluginCapability.BackgroundExecution)]
    private sealed class StartupLifetimeProbeBackgroundPlugin : IPluginBackgroundService
    {
        public static TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static bool ObservedCancellation { get; private set; }

        public static void Reset()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ObservedCancellation = false;
        }

        public async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                ObservedCancellation = true;
            }
        }
    }

    [Plugin("test.counting-datastore", "1.0.0", Capabilities = PluginCapability.DataStore)]
    private sealed class CountingDataStorePlugin : IFeatureDataProvider
    {
        public const string Name = "counting-vector";
        public static int ConstructorCalls;

        public CountingDataStorePlugin()
        {
            Interlocked.Increment(ref ConstructorCalls);
        }

        public string ProviderName => Name;

        public FeatureProviderCapabilities Capabilities => new() { SupportsReadPolicyEnforcement = true };

        public IFeatureReader Reader { get; } = Substitute.For<IFeatureReader>();

        public IFeatureWriter? Writer => null;
    }

    [Plugin("aaa-slow-after-hook", "1.0.0")]
    private sealed class SlowAfterHookPlugin : IEditHook
    {
        public int Attempts;

        public ValueTask<EditHookResult> OnBeforeEditAsync(EditHookContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(EditHookResult.Continue());

        public async ValueTask OnAfterEditAsync(EditHookContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Attempts);
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
        }
    }

    [Plugin("bbb-healthy-after-hook", "1.0.0")]
    private sealed class HealthyAfterHookPlugin : IEditHook
    {
        public int Attempts;

        public ValueTask<EditHookResult> OnBeforeEditAsync(EditHookContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(EditHookResult.Continue());

        public ValueTask OnAfterEditAsync(EditHookContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Attempts);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MutableLicenseEntitlementService(HonuaEdition edition) : ILicenseEntitlementService
    {
        private HonuaEdition _edition = edition;

        public void SetEdition(HonuaEdition edition) => _edition = edition;

        public LicenseSnapshot GetSnapshot()
            => new TestLicenseEntitlementService(_edition).GetSnapshot();

        public LicenseEntitlementDecision CheckEntitlement(string entitlementKey)
            => new TestLicenseEntitlementService(_edition).CheckEntitlement(entitlementKey);
    }

    private sealed class TestLicenseOperationPolicy : ILicenseOperationPolicy, IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public bool IsBlocked => _cts.IsCancellationRequested;

        public bool InGracePeriod => false;

        public DateTimeOffset? GraceDeadline => null;

        public CancellationToken OperationCancellation => _cts.Token;

        public void BlockOperations() => _cts.Cancel();

        public void Dispose() => _cts.Dispose();
    }
}
