// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Db.Postgres.Features.Publishing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Publishing;

[Collection("Database")]
public sealed class PostgresPromotionStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task PublishedServiceStore_RoundTripsAcrossInstances_AndFiltersLifecycleAndSource()
    {
        await using var database = await fixture.LeaseMigratedDatabaseAsync(nameof(PostgresPromotionStoreTests) + "_Published");
        var writer = new PostgresPublishedServiceStore(database.DataSource);
        var reader = new PostgresPublishedServiceStore(database.DataSource);
        var service = BuildPublishedService("service-a", "result-1");

        (await writer.TryCreateAsync(service)).Should().BeTrue();
        (await writer.TryCreateAsync(service)).Should().BeFalse();

        var stored = await reader.GetAsync(service.ServiceId);
        stored.Should().BeEquivalentTo(service);
        (await reader.ListActiveAsync()).Should().ContainSingle(item => item.ServiceId == service.ServiceId);
        (await reader.ListBySourceAsync("result-1")).Should().ContainSingle(item => item.ServiceId == service.ServiceId);

        var decommissioned = service with
        {
            Status = PublishedServiceStatus.Decommissioned,
            UpdatedAt = service.UpdatedAt.AddMinutes(1),
            Warnings = ["retired after promotion"]
        };
        await writer.SetAsync(decommissioned);

        (await reader.GetAsync(service.ServiceId)).Should().BeEquivalentTo(decommissioned);
        (await reader.ListActiveAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task PublishedServiceStore_PublicIdentityLookupFindsCaseVariantAndRefusesAmbiguity()
    {
        await using var database = await fixture.LeaseMigratedDatabaseAsync(nameof(PostgresPromotionStoreTests) + "_PublicId");
        var store = new PostgresPublishedServiceStore(database.DataSource);
        var upper = BuildPublishedService("ROADS", "result-1") with
        {
            Status = PublishedServiceStatus.Suspended,
        };
        (await store.TryCreateAsync(upper)).Should().BeTrue();
        (await store.GetAsync("roads")).Should().BeNull();
        (await store.FindByPublicIdAsync("roads")).Should().BeEquivalentTo(upper);
        (await store.FindCollidingPublicIdsAsync(["roads", "missing", "ROADS"]))
            .Should().BeEquivalentTo(["roads", "ROADS"]);

        (await store.TryCreateAsync(BuildPublishedService("roads", "result-2"))).Should().BeTrue();
        await FluentActions.Invoking(() => store.FindByPublicIdAsync("roads"))
            .Should().ThrowAsync<PublishedServiceIdentityAmbiguousException>();
        await store.SetAsync(upper with { Status = PublishedServiceStatus.Decommissioned });
        (await store.FindCollidingPublicIdsAsync(["roads", "missing"]))
            .Should().ContainSingle().Which.Should().Be("roads",
                "because inactive records still reserve the public URI");
    }

    [IntegrationTest]
    public async Task DeploymentStore_RoundTripsTransitions_AndFiltersLifecycleSourceAndTarget()
    {
        await using var database = await fixture.LeaseMigratedDatabaseAsync(nameof(PostgresPromotionStoreTests) + "_Deployments");
        var writer = new PostgresDeploymentStore(database.DataSource);
        var reader = new PostgresDeploymentStore(database.DataSource);
        var deployment = BuildDeployment("deployment-a", "service-a", "production");

        (await writer.TryCreateAsync(deployment)).Should().BeTrue();
        (await writer.TryCreateAsync(deployment)).Should().BeFalse();

        var stored = await reader.GetAsync(deployment.DeploymentId);
        stored.Should().BeEquivalentTo(deployment);
        stored!.Transitions.Should().HaveCount(3);
        (await reader.ListActiveAsync()).Should().ContainSingle(item => item.DeploymentId == deployment.DeploymentId);
        (await reader.ListBySourceAsync(DeploymentSourceKind.PublishedService, "service-a"))
            .Should().ContainSingle(item => item.DeploymentId == deployment.DeploymentId);
        (await reader.ListByTargetAsync("production"))
            .Should().ContainSingle(item => item.DeploymentId == deployment.DeploymentId);

        var retired = deployment.WithRetired("superseded by release") with { Version = 1 };
        (await writer.TrySetAsync(retired, expectedVersion: 0)).Should().BeTrue();
        (await reader.TrySetAsync(deployment.WithRetired("stale transition") with { Version = 1 }, expectedVersion: 0))
            .Should().BeFalse("a stale writer cannot overwrite the committed retirement");

        var changedSource = retired with
        {
            Source = DeploymentSource.FromPublishedService("unrelated-service"),
            Version = 2
        };
        (await writer.TrySetAsync(changedSource, expectedVersion: 1))
            .Should().BeFalse("a lifecycle transition cannot rewrite its promoted source");

        (await reader.GetAsync(deployment.DeploymentId)).Should().BeEquivalentTo(retired);
        (await reader.ListActiveAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task DeploymentStore_RejectsSameIndexedIdentityWithChangedRouteOrTenant()
    {
        await using var database = await fixture.LeaseMigratedDatabaseAsync(nameof(PostgresPromotionStoreTests) + "_Immutable");
        var store = new PostgresDeploymentStore(database.DataSource);
        var source = DeploymentSource.FromPublishedService("service-immutable");
        var deployment = Deployment.CreateDraft(
            "immutable-deployment",
            source,
            new DeploymentTarget
            {
                TargetId = "published:/maps/one",
                Kind = DeploymentKind.FeatureService,
                HostingMode = HostingMode.ManagedService,
                RoutePrefix = "/maps/one"
            },
            audit: new OperationAuditInfo { RequestedBy = "owner", TenantId = "tenant-one" })
            .WithProvisioning()
            .WithRollingOut()
            .WithActive();

        (await store.TryCreateAsync(deployment)).Should().BeTrue();
        var next = deployment.WithRetired("replaced") with { Version = 1 };
        (await store.TrySetAsync(next with
        {
            Target = next.Target with { RoutePrefix = "/maps/other" }
        }, expectedVersion: 0)).Should().BeFalse();
        (await store.TrySetAsync(next with { CreatedAt = next.CreatedAt.AddSeconds(1) }, expectedVersion: 0))
            .Should().BeFalse();
        (await store.TrySetAsync(next with
        {
            Audit = next.Audit with { TenantId = "tenant-two" }
        }, expectedVersion: 0)).Should().BeFalse();

        (await store.TrySetAsync(next, expectedVersion: 0)).Should().BeTrue();
        (await store.GetAsync(deployment.DeploymentId)).Should().BeEquivalentTo(next);
    }

    [UnitTest]
    public void AddPostgreSqlServices_RegistersDurablePromotionStores()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=honua;Password=honua"
            })
            .Build();

        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);

        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(IPublishedServiceStore) &&
            descriptor.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(IDeploymentStore) &&
            descriptor.Lifetime == ServiceLifetime.Singleton);
    }

    private static PublishedServiceRecord BuildPublishedService(string serviceId, string sourceId)
    {
        var now = new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);
        return new PublishedServiceRecord
        {
            ServiceId = serviceId,
            IntentId = "intent-a",
            SourceKind = PublishSourceKind.ResultPackage,
            SourceId = sourceId,
            TargetKind = PublishTargetKind.FeatureService,
            Status = PublishedServiceStatus.Active,
            Artifacts =
            [
                new ArtifactRef
                {
                    ArtifactId = "artifact-a",
                    Kind = ArtifactKind.FeatureLayer,
                    Label = "Result layer",
                    Uri = "honua://results/result-1/artifacts/artifact-a",
                    ContentType = "application/geo+json",
                    Metadata = new Dictionary<string, string> { ["table"] = "result_a" }
                }
            ],
            Endpoint = "/rest/services/service-a/FeatureServer",
            RefreshPolicy = RefreshPolicy.Manual(),
            PublishedAt = now,
            UpdatedAt = now,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "operator@example.com",
                CorrelationId = "corr-a",
                IdempotencyKey = "publish-a"
            }
        };
    }

    private static Deployment BuildDeployment(string deploymentId, string serviceId, string targetId)
        => Deployment.CreateDraft(
                deploymentId,
                DeploymentSource.FromPublishedService(serviceId),
                new DeploymentTarget
                {
                    TargetId = targetId,
                    Kind = DeploymentKind.FeatureService,
                    HostingMode = HostingMode.ManagedService,
                    RoutePrefix = "/services/service-a",
                    Environment = "production",
                    Labels = new Dictionary<string, string> { ["region"] = "us-west" }
                },
                audit: new OperationAuditInfo
                {
                    RequestedBy = "operator@example.com",
                    CorrelationId = "corr-deploy"
                })
            .WithProvisioning("allocate")
            .WithRollingOut(reason: "roll out")
            .WithActive("https://example.test/services/service-a", "promote");
}
