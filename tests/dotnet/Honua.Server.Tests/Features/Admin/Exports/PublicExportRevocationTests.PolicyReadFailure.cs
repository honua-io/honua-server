// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.SharedCaching;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Tests.Features.Alerts;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using DomainAccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed partial class PublicExportRevocationTests
{
    [UnitTest]
    public async Task SweepEligibility_WhenPolicyStoreThrows_DoesNotRevokeOrDeletePromotedExport()
    {
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions { RoadsAllowAnonymous = false });

        await setup.Service.SweepEligibilityAsync(CancellationToken.None);

        setup.StateStore.Promoted.Keys.Should().Contain("parcels");
        setup.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v1/collection.json");
        setup.StateStore.Revocations.Values.Should().NotContain(r => r.PublicationId == "parcels");
        setup.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "roads" && r.State == PublicExportRevocationState.Completed);
        setup.ServiceLogs.Diagnostics.Should()
            .Contain("Warning PublicExportRevocationService:")
            .And.Contain("parcels (layer pub-parcels)");
    }

    [UnitTest]
    public async Task PromoteAsync_WhenPolicyStoreThrows_RefusesPromotion()
    {
        var harness = PromotionHarness.Create();
        var eligibility = CreatePolicyEligibility(new ToggleableThrowingRlsSource(_ => true));
        var snapshot = PromotionHarness.CreateSnapshot(harness.Input.Resource, harness.Input.Service);
        using var logs = new ErrorLogCapture();
        var promoter = new PublicExportPromoter(
            new PublicExportPromoterDependencies
            {
                PrivateStorage = harness.PublicStorage.Storage.Object,
                Eligibility = eligibility,
                GraphProvider = new DynamicGraphProvider(() => snapshot),
                Revocation = harness.Revocation,
                StateStore = harness.StateStore,
                Canary = new ReadableCanary(),
                OpsNotifier = new NoOpOpsNotifier(),
                Logger = logs.CreateLogger<PublicExportPromoter>()
            },
            harness.Destination);

        var status = await promoter.PromoteAsync(harness.Input, CancellationToken.None);

        status.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        status.Reason.Should().Be(PublicExportEligibility.ReasonPolicyEvaluationFailed);
        harness.PublicStorage.Objects.Should().BeEmpty();
        harness.StateStore.Promoted.Should().BeEmpty();
        logs.Diagnostics.Should().Contain("layer pub-parcels").And.Contain("Transient policy database outage");
    }

    [UnitTest]
    public async Task HostedService_WhenPolicyStoreThrows_RetriesOnNextTickAndEscalatesWhenPersistent()
    {
        var shouldThrow = true;
        var parcelsAllowAnonymous = true;
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions
        {
            RoadsAllowAnonymous = true,
            ShouldThrow = resourceId => shouldThrow && resourceId == "res-parcels",
            ParcelsAllowAnonymous = () => parcelsAllowAnonymous
        });
        var clock = new AdjustableAlertClock();
        using var hosted = setup.CreateHostedService(clock);

        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.StateStore.Promoted.Keys.Should().Contain("parcels");
        setup.RlsSource.Calls.Should().Be(1);

        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.RlsSource.Calls.Should().Be(2);
        setup.HostedLogs.Diagnostics.Should().BeEmpty();

        clock.Advance(PublicExportRevocationHostedService.DelayUntilNextSweep(2));
        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.RlsSource.Calls.Should().Be(3);
        setup.HostedLogs.Diagnostics.Should().Contain("Error PublicExportRevocationHostedService:");

        shouldThrow = false;
        parcelsAllowAnonymous = false;
        clock.Advance(PublicExportRevocationHostedService.DelayUntilNextSweep(3));
        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.StateStore.Promoted.Keys.Should().NotContain("parcels");
        setup.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" && r.State == PublicExportRevocationState.Completed);
    }

    private sealed record PolicyFailureOptions
    {
        public bool RoadsAllowAnonymous { get; init; }
        public Func<string, bool>? ShouldThrow { get; init; }
        public Func<bool>? ParcelsAllowAnonymous { get; init; }
        public Action<IServiceCollection>? ConfigurePolicies { get; init; }
    }

    private sealed record PolicyGraphAccess
    {
        public bool ParcelsAllowAnonymous { get; init; }
        public bool RoadsAllowAnonymous { get; init; }
    }

    private static PolicyFailureSetup CreatePolicyFailureSetup(PolicyFailureOptions options)
    {
        var rlsSource = new ToggleableThrowingRlsSource(options.ShouldThrow ?? (resourceId => resourceId == "res-parcels"));
        var publicStorage = CreatePublicParcelsAndRoadsStorage();
        var stateStore = CreatePromotedParcelsAndRoadsStore();
        var destination = new PublicPublicationDestination(publicStorage.Storage.Object, new Uri("https://cdn.example.test/"));
        var graphProvider = new DynamicGraphProvider(() => BuildPolicyGraph(new PolicyGraphAccess
        {
            ParcelsAllowAnonymous = options.ParcelsAllowAnonymous?.Invoke() ?? true,
            RoadsAllowAnonymous = options.RoadsAllowAnonymous
        }));
        var serviceLogs = new ErrorLogCapture();
        var hostedLogs = new ErrorLogCapture();
        var service = new PublicExportRevocationService(
            new PublicExportRevocationDependencies
            {
                StateStore = stateStore,
                Eligibility = CreatePolicyEligibility(rlsSource, options.ConfigurePolicies),
                GraphProvider = graphProvider,
                CdnInvalidation = new CdnInvalidationService(new CompletedCdnInvalidator(), NullLogger<CdnInvalidationService>.Instance),
                OpsNotifier = new NoOpOpsNotifier(),
                Configuration = CreateDistributionConfig(),
                SweepRequest = new PublicExportSweepRequest(),
                Destination = destination,
                StatusReader = new CompletedInvalidationStatusReader()
            },
            serviceLogs.CreateLogger<PublicExportRevocationService>());
        return new PolicyFailureSetup
        {
            Service = service,
            Destination = destination,
            StateStore = stateStore,
            PublicStorage = publicStorage,
            RlsSource = rlsSource,
            ServiceLogs = serviceLogs,
            HostedLogs = hostedLogs
        };
    }

    private static FakePublicStorage CreatePublicParcelsAndRoadsStorage()
    {
        var storage = new FakePublicStorage();
        storage.Objects["data/publications/parcels/v1/collection.json"] = [1];
        storage.Objects["data/publications/roads/v1/collection.json"] = [2];
        storage.Objects["data/catalog.json"] = "{}"u8.ToArray();
        return storage;
    }

    private static InMemoryPublicExportStateStore CreatePromotedParcelsAndRoadsStore()
    {
        var store = new InMemoryPublicExportStateStore();
        store.Promoted["parcels"] = PromotedParcels();
        store.Promoted["roads"] = new PromotedExportRecord
        {
            PublicationId = "roads",
            Version = "v1",
            ServiceId = "svc-roads",
            ResourceId = "res-roads",
            Title = "Roads",
            CollectionUrl = "https://cdn.example.test/data/publications/roads/v1/collection.json",
            CatalogUrl = "https://cdn.example.test/data/catalog.json"
        };
        return store;
    }

    private static PublicExportEligibility CreatePolicyEligibility(
        IRowLevelSecurityFilterSource rlsSource,
        Action<IServiceCollection>? configurePolicies = null)
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => call.ArgAt<AccessPolicy?>(1)?.AllowAnonymous == false
                ? DomainAccessDecision.RequiresAuth("Restricted")
                : DomainAccessDecision.Allowed());
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => Task.FromResult(call.ArgAt<AccessPolicy?>(1)?.AllowAnonymous == false
                ? DomainAccessDecision.RequiresAuth("Restricted")
                : DomainAccessDecision.Allowed()));
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(DomainAccessDecision.Allowed());
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult(DomainAccessDecision.Allowed()));

        var services = new ServiceCollection();
        services.AddSingleton(evaluator);
        services.AddSingleton(rlsSource);
        configurePolicies?.Invoke(services);
        return new PublicExportEligibility(services.BuildServiceProvider());
    }

    private static IConfiguration CreateDistributionConfig()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PublicExportRevocationService.DistributionIdSetting] = "E123DIST" })
            .Build();

    private static MetadataV2GraphSnapshot BuildPolicyGraph(PolicyGraphAccess access)
        => new(
            new MetadataV2Graph
            {
                Revision = 2,
                Services =
                [
                    new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "parcels-svc" } },
                    new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-roads", Name = "roads-svc" } }
                ],
                Resources =
                [
                    new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" }, AccessPolicy = new AccessPolicy { AllowAnonymous = access.ParcelsAllowAnonymous } },
                    new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-roads", Name = "roads" }, AccessPolicy = new AccessPolicy { AllowAnonymous = access.RoadsAllowAnonymous } }
                ],
                Publications =
                [
                    new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels", Name = "parcels" }, ServiceId = "svc-parcels", ResourceId = "res-parcels", LayerIndex = 0 },
                    new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-roads", Name = "roads" }, ServiceId = "svc-roads", ResourceId = "res-roads", LayerIndex = 1 }
                ]
            },
            "etag-2",
            DateTimeOffset.UtcNow);

    private sealed class PolicyFailureSetup : IDisposable
    {
        public required PublicExportRevocationService Service { get; init; }
        public required IPublicPublicationDestination Destination { get; init; }
        public required InMemoryPublicExportStateStore StateStore { get; init; }
        public required FakePublicStorage PublicStorage { get; init; }
        public required ToggleableThrowingRlsSource RlsSource { get; init; }
        public required ErrorLogCapture ServiceLogs { get; init; }
        public required ErrorLogCapture HostedLogs { get; init; }

        public PublicExportRevocationHostedService CreateHostedService(TimeProvider timeProvider)
        {
            var services = new ServiceCollection();
            services.AddSingleton(Destination);
            services.AddSingleton(Service);
            return new PublicExportRevocationHostedService(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                HostedLogs.CreateLogger<PublicExportRevocationHostedService>(),
                timeProvider);
        }

        public void Dispose()
        {
            ServiceLogs.Dispose();
            HostedLogs.Dispose();
        }
    }

    private sealed class ToggleableThrowingRlsSource(Func<string, bool> shouldThrow) : IRowLevelSecurityFilterSource
    {
        public int Calls { get; private set; }

        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
        {
            if (string.Equals(resource.Metadata.Id, "res-parcels", StringComparison.Ordinal))
            {
                Calls++;
            }

            if (shouldThrow(resource.Metadata.Id))
            {
                throw new InvalidOperationException("Transient policy database outage");
            }

            return Task.FromResult<SqlFragment?>(null);
        }
    }

    private sealed class DynamicGraphProvider(Func<MetadataV2GraphSnapshot> snapshotFactory) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshotFactory());

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
    }

    private sealed class CompletedCdnInvalidator : ICdnInvalidator
    {
        public Task<CdnInvalidationResult> InvalidateAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
            => Task.FromResult(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, "INV-1"));
    }

    private sealed class CompletedInvalidationStatusReader : ICdnInvalidationStatusReader
    {
        public Task<CdnInvalidationStatusResult> ReadAsync(CdnInvalidationReceipt receipt, CancellationToken cancellationToken = default)
            => Task.FromResult(new CdnInvalidationStatusResult(CdnInvalidationStatus.Completed));
    }

    private sealed class ReadableCanary : IPublicExportCanary
    {
        public Task<PublicExportCanaryResult> CheckAsync(Uri publicUrl, CancellationToken cancellationToken)
            => Task.FromResult(PublicExportCanaryResult.Readable);
    }

    private sealed class NoOpOpsNotifier : IPublicExportOpsNotifier
    {
        public Task NotifyCanaryFailedAsync(PublicExportCanaryFailure failure, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task NotifyRevocationFailedAsync(PublicExportRevocationRecord record, string detail, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
