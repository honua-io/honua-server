// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed partial class CustomCodeSubmitTests
{
    [UnitTheory]
    [InlineData("https://github.com\\honua-io\\example.git")]
    [InlineData("https://github.com/honua-io/exam ple.git")]
    [InlineData("https://github.com/honua-io/exam\tple.git")]
    [InlineData("https://github.com/honua-io/@scope/example.git")]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RepoUrlWithUnsupportedCharacters_Rejected(string repoUrl)
    {
        var sut = CreateService();

        var act = async () => await sut.SubmitJobAsync(
            CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata(repoUrl: repoUrl));

        await act.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*repo_url*");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_WorkerReceivesTheCanonicalValidatedRepoUrl()
    {
        var sut = CreateService(options => options.RepoAllowlist = ["github.com/honua-io"]);
        var metadata = CustomCodeMetadata(repoUrl: "https://GitHub.com:443/other/../honua-io/example.git");

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        const string canonical = "https://github.com/honua-io/example.git";
        job.Spec.Parameters[CustomCodeJobContract.RepoUrlParam].Should().Be(canonical);
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RepoUrlEnvName)].Should().Be(canonical);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OutputPrefixIsThePerJobBrokerUri()
    {
        var job = await CreateService().SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.OutputPrefixEnvName)]
            .Should().Be($"s3://honua-broker/{job.OperationId}", "both worker harnesses require an s3:// output prefix");
    }

    [UnitTheory]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("10", 3)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCodeWithoutRegisteredWorkload_RequestedAttemptsLimitTheJobWithinThePlatformMaximum(
        string requestedAttempts, int expectedMaxAttempts)
    {
        var metadata = CustomCodeMetadata();
        metadata[GpResourceProfile.RetryAttemptsRequestKey] = requestedAttempts;

        var job = await CreateService().SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        job.RetryPolicy.Should().NotBeNull();
        job.RetryPolicy!.MaxAttempts.Should().Be(expectedMaxAttempts);
    }

    [UnitTheory]
    [InlineData("1", 1)]
    [InlineData(null, 2)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCodeWithRegisteredWorkload_RequestedAttemptsWinOverTheWorkloadDefault(
        string? requestedAttempts, int expectedMaxAttempts)
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "customcode-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Custom-code remote",
                ArtifactReference = "ecr/honua-customcode-py:latest",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile,
                Parameters = new Dictionary<string, string>
                {
                    [GpResourceProfile.BatchRetryAttemptsKey] = "2"
                }
            }
        });
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult { Status = ExecutionJobStatus.Provisioning, ProviderOperationId = "job-cc-1" });
        var metadata = CustomCodeMetadata();
        if (requestedAttempts is not null)
        {
            metadata[GpResourceProfile.RetryAttemptsRequestKey] = requestedAttempts;
        }

        var job = await CreateService(workloadRegistry: workloadRegistry, backends: [backend])
            .SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        job.RetryPolicy.Should().NotBeNull();
        job.RetryPolicy!.MaxAttempts.Should().Be(expectedMaxAttempts);
    }
}
