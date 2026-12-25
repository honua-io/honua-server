// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

// Each job opens its own service scope, and a layer of the submitter's tenant is invisible to a scope without that tenant.
public sealed class JobSubmitterTenantTests
{
    private readonly List<(string? Tenant, TenantContextSource Source)> _tenants = [];

    [UnitTest]
    [Operation(Operations.Security)]
    public async Task CopyFeatures_ReadsLayersAsTheSubmittersTenant()
    {
        var copier = Substitute.For<IFeatureLayerCopyService>();
        copier.CopyAsync(default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(new FeatureLayerCopyResult(2, 1, 4326));
        await using var services = ServicesRecordingTheTenantOf(copier);

        await RunAsSubmitterAsync(
            new CopyFeaturesExecutor(
                services.GetRequiredService<IServiceScopeFactory>(), Options(), NullLogger<CopyFeaturesExecutor>.Instance),
            JobFor(CopyFeaturesExecutor.HandledProcessId, ("sourceLayerId", "1"), ("targetLayerName", "Copy")));

        ShouldHaveRunAsTheSubmittersTenant();
    }

    [UnitTest]
    [Operation(Operations.Security)]
    public async Task LayerAnalysis_ReadsLayersAsTheSubmittersTenant()
    {
        var source = Substitute.For<IDagFeatureSource>();
        source.SourceId.Returns("source.honua-layer");
        await using var services = ServicesRecordingTheTenantOf(source);

        await RunAsSubmitterAsync(
            new LayerDissolveExecutor(
                services.GetRequiredService<IServiceScopeFactory>(), Options(), NullLogger<LayerDissolveExecutor>.Instance),
            JobFor(LayerDissolveExecutor.HandledProcessId, ("layerId", "1")));

        ShouldHaveRunAsTheSubmittersTenant();
    }

    [UnitTest]
    [Operation(Operations.Security)]
    public async Task JobInputNames_AreResolvedAsTheSubmittersTenant()
    {
        var catalog = Substitute.For<IMetadataV2GraphProvider>();
        catalog.GetCurrentAsync(default).ReturnsForAnyArgs(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "test", DateTimeOffset.UnixEpoch));
        await using var services = ServicesRecordingTheTenantOf(catalog);
        var binder = new JobInputLayerBinder(
            NullLayerAccessAuthorizer.Instance, new HttpContextAccessor(), services.GetRequiredService<IServiceScopeFactory>());
        var plan = new AnalysisPlan
        {
            PlanId = "plan",
            IntentId = "intent",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "analytics.spatial-join",
                    Inputs = new Dictionary<string, string> { ["layerId"] = "parcels/0", ["joinLayerId"] = "5" }
                }
            ]
        };

        using (JobSecurityScope.Begin(Submitter))
        {
            var resolve = () => binder.ResolveNamesAsync(
                plan, new(new BuiltInProcessCatalog(), new ClaimsPrincipal(new ClaimsIdentity("Test"))), CancellationToken.None);
            await resolve.Should().ThrowAsync<GeoprocessingAuthorizationException>("the empty catalog has no such layer");
        }

        ShouldHaveRunAsTheSubmittersTenant();
    }

    private static JobSecurityContext Submitter => new("analyst", "owner", []);

    private void ShouldHaveRunAsTheSubmittersTenant()
        => _tenants.Should().NotBeEmpty().And.AllBeEquivalentTo(
            ("owner", TenantContextSource.Header), "a claim would tie an administrator's job to that tenant's connections");

    private ServiceProvider ServicesRecordingTheTenantOf<TService>(TService service)
        where TService : class
        => new ServiceCollection()
            .AddScoped<RequestTenantContext>()
            .AddScoped<ITenantContext>(scope => scope.GetRequiredService<RequestTenantContext>())
            .AddScoped(scope =>
            {
                var tenant = scope.GetRequiredService<ITenantContext>();
                _tenants.Add((tenant.TenantId, tenant.Source));
                return service;
            })
            .BuildServiceProvider();

    private static async Task RunAsSubmitterAsync(IJobExecutor executor, ExecutionJobRecord job)
    {
        using var submitter = JobSecurityScope.Begin(Submitter);
        await executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None);
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options()
    {
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return options;
    }

    private static ExecutionJobRecord JobFor(string processId, params (string Name, string Value)[] inputs) => new()
    {
        OperationId = "job-1",
        Status = ExecutionJobStatus.Running,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = $"geoprocessing:{processId}",
            Parameters = inputs.Select(input => ($"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.{input.Name}", input.Value))
                .Append(("protocolProcessId", processId))
                .Append((ExecutionJobParameterKeys.GeoprocessingProcessDefinitions, processId))
                .ToDictionary(pair => pair.Item1, pair => pair.Item2)
        }
    };
}
