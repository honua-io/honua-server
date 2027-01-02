// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class PackReleaseProcessCatalogTests
{
    private const string ValidDigest = "sha256:21432069250b9b3fc6312d429805be1b5a044b6d8a6427182d394b0030b8cc93";
    private const string ImageDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ValidImage = "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@" + ImageDigest;
    private const string JobDefArn = "arn:aws:batch:us-west-2:123456789012:job-definition/honua-gpu:1";

    [UnitTest]
    public async Task BackgroundRefreshFailure_LogsWarningPreservesSnapshotAndBacksOff()
    {
        var fixture = CreateDurableFixture();
        await fixture.Catalog.RefreshAsync();
        fixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
        fixture.Store.ClearReceivedCalls();

        fixture.NextFailure = new InvalidOperationException("release store outage");
        fixture.Clock.Advance(TimeSpan.FromSeconds(20));

        fixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();

        var logged = await fixture.Logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        logged.Level.Should().Be(LogLevel.Warning);
        logged.Exception.Should().BeSameAs(fixture.NextFailure);
        fixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
        fixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
        await fixture.Store.Received(1).ListBindingsAsync(Arg.Any<CancellationToken>());

        fixture.Clock.Advance(TimeSpan.FromSeconds(16));
        fixture.NextFailure = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (fixture.Store.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IGpProcessReleaseStore.ListBindingsAsync)) < 2
            && DateTime.UtcNow < deadline)
        {
            fixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
            await Task.Delay(10);
        }

        await fixture.Store.Received(2).ListBindingsAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void AddGeoprocessing_RegistersWarmupHostedServiceAndCatalogLogger()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeoprocessing(new ConfigurationBuilder().Build());

        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(PackReleaseProcessCatalogWarmupService));

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<PackReleaseProcessCatalog>().Logger.Should().NotBeNull();
    }

    [UnitTest]
    public async Task WarmupService_PopulatesDurableCatalogAndSkipsWhenDisabled()
    {
        var disabledFixture = CreateDisabledDurableFixture();
        var disabledWarmup = new PackReleaseProcessCatalogWarmupService(
            disabledFixture.Catalog, NullLogger<PackReleaseProcessCatalogWarmupService>.Instance);
        await disabledWarmup.StartAsync(CancellationToken.None);
        await disabledFixture.Store.DidNotReceive().ListBindingsAsync(Arg.Any<CancellationToken>());

        var enabledFixture = CreateDurableFixture();
        enabledFixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().BeNull();
        var warmup = new PackReleaseProcessCatalogWarmupService(
            enabledFixture.Catalog, NullLogger<PackReleaseProcessCatalogWarmupService>.Instance);

        await warmup.StartAsync(CancellationToken.None);
        enabledFixture.Catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
    }

    private static DurableCatalogFixture CreateDurableFixture()
        => CreateDurableFixture(new GpuPacksOptions { Enabled = true });

    private static DurableCatalogFixture CreateDisabledDurableFixture()
        => CreateDurableFixture(new GpuPacksOptions { Enabled = false });

    private static DurableCatalogFixture CreateDurableFixture(GpuPacksOptions gpuOptions)
    {
        var fixture = new DurableCatalogFixture();
        var lockDoc = CreatePackLock();
        ConfigureDurableStore(fixture, lockDoc);

        var options = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        options.CurrentValue.Returns(gpuOptions);
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey)
            .Returns(new LicenseEntitlementDecision(
                FeatureCatalog.GpuGeoprocessingKey, true, HonuaEdition.Pro, LicenseValidationState.Valid, HonuaEdition.Pro, ""));

        fixture.Catalog = new PackReleaseProcessCatalog(fixture.Store, options, license)
        {
            Clock = fixture.Clock,
            Logger = CreateSignaledLogger(fixture.Logged),
        };
        return fixture;
    }

    private static void ConfigureDurableStore(DurableCatalogFixture fixture, GpProcessReleaseLock lockDoc)
    {
        var binding = new GpProcessBinding
        {
            Process = lockDoc.Process.Name,
            LockDigest = lockDoc.Digest,
            BindingVersion = 1,
            Operation = "deploy",
            ActivatedBy = "tester",
            ActivatedAt = DateTimeOffset.UtcNow,
            Targets = [new GpProcessBindingTarget { Kind = "aws-batch", Image = ValidImage, JobDefinitionArn = JobDefArn }],
        };
        var release = new GpProcessReleaseRecord
        {
            Digest = lockDoc.Digest,
            Lock = lockDoc,
            PublishedBy = "tester",
            PublishedAt = DateTimeOffset.UtcNow,
        };

        fixture.Store.ListBindingsAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Yield();
            if (fixture.NextFailure is { } error)
            {
                throw error;
            }

            return (IReadOnlyList<GpProcessBinding>)[binding];
        });
        fixture.Store.GetReleaseAsync(lockDoc.Digest, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Yield();
            return (GpProcessReleaseRecord?)release;
        });
    }

    private static ILogger<PackReleaseProcessCatalog> CreateSignaledLogger(
        TaskCompletionSource<(LogLevel Level, Exception? Exception)> logged)
    {
        var logger = Substitute.For<ILogger<PackReleaseProcessCatalog>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
#pragma warning disable CA1873 // NSubstitute matcher expressions do not evaluate logging arguments at runtime.
        logger.When(item => item.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<Arg.AnyType>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<Arg.AnyType, Exception?, string>>()))
            .Do(call => logged.TrySetResult(((LogLevel)call.Args()[0]!, call.Args()[3] as Exception)));
#pragma warning restore CA1873
        return logger;
    }

    private static GpProcessReleaseLock CreatePackLock() => new()
    {
        Process = new GpReleaseProcess
        {
            Name = "gpu-raster-ops",
            Version = "0.2.0",
            Runtime = "python",
            Entrypoint = "packs.gpu_raster_ops.tool:execute",
            Contract = new GpReleaseContract { InputSchemaSha256 = ValidDigest, OutputSchemaSha256 = ValidDigest },
        },
        Source = new GpReleaseSource
        {
            Repository = "honua-io/honua-nvidia-packs",
            Sha = "e2f4fc575711fd6ed2c84bc2ab7e2926d6395286",
            DescriptorPath = "packs/gpu_raster_ops/pack.yaml",
        },
        DependencyLock = new GpReleaseFileDigest { Path = "requirements.lock", Sha256 = ValidDigest },
        RuntimeImage = new GpReleaseRuntimeImage { Reference = ValidImage, Digest = ImageDigest },
        WorkflowVersion = "1.0.0",
        ConfigurationReferences = [],
        Targets = [new GpReleaseTarget { Kind = "aws-batch", WorkerImageDigest = ImageDigest, JobDefinitionName = "honua-gpu" }],
        Compatibility = new GpReleaseCompatibility { ServerContractVersion = new GpReleaseContractWindow { Minimum = 1, Maximum = 1 } },
        Artifacts = [new GpReleaseArtifact { Name = "hillshade.tif", Sha256 = ValidDigest, SizeBytes = 1024 }],
        ValidationReceipts = [new GpReleaseValidationReceipt { Name = "gpu-smoke", Sha256 = ValidDigest, Status = "pass" }],
        GeneratedAt = "2026-12-11T00:00:00Z",
        ManagedPack = CreateManagedPack(),
    };

    private static GpReleaseManagedPack CreateManagedPack() => new()
    {
        ExecutionMode = GpReleaseManagedPack.BakedPackMode,
        RuntimeProfile = RuntimeProfiles.GpuPack,
        GpuResources = new GpReleaseGpuResources(),
        AdmissionLimits = new GpReleaseAdmissionLimits { RequiredStacItemCount = 0 },
        ProtocolMetadata = new GpReleaseProtocolMetadata
        {
            OgcProcessId = "honua.gpu.raster_ops",
            GpServerTaskName = "GpuRasterOps",
            Title = "GPU Raster Ops",
        },
    };

    private sealed class DurableCatalogFixture
    {
        public IGpProcessReleaseStore Store { get; } = Substitute.For<IGpProcessReleaseStore>();
        public MutableTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));
        public TaskCompletionSource<(LogLevel Level, Exception? Exception)> Logged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? NextFailure { get; set; }
        public PackReleaseProcessCatalog Catalog { get; set; } = null!;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
