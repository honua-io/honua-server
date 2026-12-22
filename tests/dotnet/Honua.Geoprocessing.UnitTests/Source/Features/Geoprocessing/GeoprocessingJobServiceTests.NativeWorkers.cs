// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed partial class GeoprocessingJobServiceTests
{
    [UnitTest]
    public async Task SubmitJob_NativeOperationWithoutANativeWorker_IsRefusedBeforeAJobIsStored()
    {
        var store = new InMemoryExecutionJobStore();
        var service = CreateStoreBackedService(store, LocalOnlyRegistry());

        var act = () => service.SubmitJobAsync(NativeGdalPlan(), null, CreateStablePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*'gdal.gdalwarp'*native GDAL worker*");
        (await store.ListActiveAsync()).Should().BeEmpty();
    }

    [UnitTest]
    public async Task SubmitJob_DatumShiftReprojectWithoutANativeWorker_NamesTheOperation()
    {
        var store = new InMemoryExecutionJobStore();
        var service = CreateStoreBackedService(store, LocalOnlyRegistry());

        var act = () => service.SubmitJobAsync(CreateReprojectPlan("4267", "4326"), null, CreateStablePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*'transform.reproject'*native GDAL worker*");
        (await store.ListActiveAsync()).Should().BeEmpty();
    }

    [UnitTest]
    public async Task SubmitJob_NativeOperationWithoutANativeWorker_IsRefusedBeforeApprovalIsRequested()
    {
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.Required("test-policy"));
        var service = CreateStoreBackedService(new InMemoryExecutionJobStore(), LocalOnlyRegistry());

        var act = () => service.SubmitJobAsync(NativeGdalPlan(), null, CreateStablePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*native GDAL worker*");
    }

    [UnitTest]
    public async Task EnsurePlanExecutionTierAuthorized_NativeOperationWithoutANativeWorker_IsRefused()
    {
        var service = CreateStoreBackedService(new InMemoryExecutionJobStore(), LocalOnlyRegistry());

        var act = () => service.EnsurePlanExecutionTierAuthorizedAsync(NativeGdalPlan(), CreateStablePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*'gdal.gdalwarp'*native GDAL worker*");
    }

    [UnitTest]
    public async Task SubmitJob_NativeOperationWithARunningLocalWorker_IsQueued()
    {
        var service = CreateStoreBackedService(
            new InMemoryExecutionJobStore(), LocalOnlyRegistry(), workerPresence: new StubJobWorkerPresence(RuntimeProfiles.Native));

        var job = await service.SubmitJobAsync(NativeGdalPlan(), null, CreateStablePrincipal());

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        job.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);
    }

    [UnitTest]
    public async Task SubmitJob_NativeOperationWithAConfiguredWorkloadWhoseWorkerIsDown_IsQueued()
    {
        var registry = Substitute.For<IExecutionJobDefinitionRegistry>();
        registry.ListAsync(Arg.Any<CancellationToken>()).Returns([RuntimeWorkload("local-native", RuntimeProfiles.Native, "local")]);
        var service = CreateStoreBackedService(new InMemoryExecutionJobStore(), registry);

        var job = await service.SubmitJobAsync(NativeGdalPlan(), null, CreateStablePrincipal());

        job.Status.Should().Be(ExecutionJobStatus.Queued);
    }

    [UnitTest]
    public async Task SubmitJob_KeyedReplayAfterTheNativeWorkerIsRemoved_ReturnsTheAcceptedJob()
    {
        var store = new InMemoryExecutionJobStore();
        var principal = CreateStablePrincipal();
        var accepted = await CreateStoreBackedService(
                store, LocalOnlyRegistry(), workerPresence: new StubJobWorkerPresence(RuntimeProfiles.Native))
            .SubmitJobAsync(NativeGdalPlan(), "native-replay", principal);

        var replay = await CreateStoreBackedService(store, LocalOnlyRegistry())
            .SubmitJobAsync(NativeGdalPlan(), "native-replay", principal);

        replay.OperationId.Should().Be(accepted.OperationId);
    }

    private static IExecutionJobDefinitionRegistry LocalOnlyRegistry()
    {
        var registry = Substitute.For<IExecutionJobDefinitionRegistry>();
        registry.ListAsync(Arg.Any<CancellationToken>()).Returns([RuntimeWorkload("local", null, "local")]);
        return registry;
    }
}
