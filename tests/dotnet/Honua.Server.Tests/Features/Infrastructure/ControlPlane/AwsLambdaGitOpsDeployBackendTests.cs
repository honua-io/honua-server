// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class AwsLambdaGitOpsDeployBackendTests
{
    [Fact]
    public async Task PlanAsync_RejectsLatestAsDesiredRevision()
    {
        var backend = new AwsLambdaGitOpsDeployBackend(
            new StubAwsLambdaAliasClient(),
            NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var plan = await backend.PlanAsync(CreateSpec("$LATEST"));

        plan.IsReadyToSubmit.Should().BeFalse();
        plan.BlockingReasons.Should().Contain(reason => reason.Contains("$LATEST", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData("+1")]
    [InlineData(" 1 ")]
    public async Task PlanAsync_RejectsNonCanonicalNumericDesiredRevision(string desiredRevision)
    {
        var backend = new AwsLambdaGitOpsDeployBackend(
            new StubAwsLambdaAliasClient(),
            NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var plan = await backend.PlanAsync(CreateSpec(desiredRevision));

        plan.IsReadyToSubmit.Should().BeFalse();
        plan.BlockingReasons.Should().Contain(reason => reason.Contains("published numeric version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAsync_UpdatesAliasToDesiredVersionAndCapturesPreviousRevision()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var submission = await backend.StartAsync(CreateOperation(desiredRevision: "42", currentRevision: null));

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        submission.ObservedRevision.Should().Be("41");
        aliasClient.LastUpdatedVersion.Should().Be("42");
    }

    [Fact]
    public async Task StartAsync_WithCanaryWeight_RoutesPartialTrafficToDesiredVersion()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var submission = await backend.StartAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: null,
            parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lambda.alias_name"] = "live",
                ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda",
                ["telemetry.connection"] = "prod-prom",
                ["lambda.canary_weight_percentage"] = "10"
            }));

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        submission.ObservedRevision.Should().Be("41");
        aliasClient.LastUpdatedVersion.Should().Be("41");
        aliasClient.LastAdditionalVersionWeights.Should().Contain(new KeyValuePair<string, double>("42", 0.10d));
    }

    [Fact]
    public async Task ObserveAsync_ReturnsSucceededWhenAliasPointsToDesiredVersion()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "42"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.ObserveAsync(CreateOperation(desiredRevision: "42", currentRevision: "41", status: WorkflowOperationStatus.Reconciling));

        observation.Status.Should().Be(WorkflowOperationStatus.Succeeded);
        observation.ObservedRevision.Should().Be("42");
    }

    [Fact]
    public async Task ObserveAsync_WithCanaryWeight_RecommendsPromotionAfterTelemetry()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41",
                AdditionalVersionWeights = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["42"] = 0.10d
                }
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.ObserveAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: "41",
            status: WorkflowOperationStatus.Reconciling,
            parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lambda.alias_name"] = "live",
                ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda",
                ["telemetry.connection"] = "prod-prom",
                ["lambda.canary_weight_percentage"] = "10"
            }));

        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        observation.PromotionRecommended.Should().BeTrue();
        observation.Message.Should().Contain("10");
    }

    [Fact]
    public async Task PromoteAsync_CompletesWeightedCanaryShift()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41",
                AdditionalVersionWeights = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["42"] = 0.10d
                }
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.PromoteAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: "41",
            status: WorkflowOperationStatus.Reconciling,
            parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lambda.alias_name"] = "live",
                ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda",
                ["telemetry.connection"] = "prod-prom",
                ["lambda.canary_weight_percentage"] = "10"
            }));

        observation.Status.Should().Be(WorkflowOperationStatus.Succeeded);
        observation.ObservedRevision.Should().Be("42");
        aliasClient.LastUpdatedVersion.Should().Be("42");
        aliasClient.LastAdditionalVersionWeights.Should().BeEmpty();
    }

    [Fact]
    public async Task RollbackAsync_UsesCapturedCurrentRevision()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "42"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.RollbackAsync(CreateOperation(desiredRevision: "42", currentRevision: "41", status: WorkflowOperationStatus.Reconciling));

        observation.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        observation.ObservedRevision.Should().Be("41");
        aliasClient.LastUpdatedVersion.Should().Be("41");
    }

    [Fact]
    public async Task ObserveAsync_WhenAliasStillPointsToDesiredDuringRollback_StaysRollbackRequested()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "42"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.ObserveAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: "41",
            status: WorkflowOperationStatus.RollbackRequested));

        observation.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        observation.ObservedRevision.Should().Be("42");
        observation.Message.Should().Contain("still converging on rollback version '41'");
    }

    [Fact]
    public async Task ObserveAsync_WhenAliasPointsToPreviousVersionAfterRollback_ReturnsRolledBack()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(
            aliasClient,
            NullLogger<AwsLambdaGitOpsDeployBackend>.Instance,
            RollbackDataPlaneTestSupport.HealthyProbe());
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lambda.alias_name"] = "live",
            ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda"
        };
        RollbackDataPlaneTestSupport.AddProof(parameters);

        var observation = await backend.ObserveAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: "41",
            status: WorkflowOperationStatus.RollbackRequested,
            parameters: parameters));

        observation.Status.Should().Be(WorkflowOperationStatus.RolledBack);
        observation.ObservedRevision.Should().Be("41");
    }

    [Fact]
    public async Task RollbackAsync_WhenCurrentRevisionIsNull_ReturnsManualInterventionRequired()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "42"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.RollbackAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: null,
            status: WorkflowOperationStatus.Reconciling));

        observation.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        observation.Message.Should().Contain("previously observed Lambda version");
        aliasClient.LastUpdatedVersion.Should().BeNull();
    }

    [Fact]
    public async Task StartAsync_WithServiceUrlParameter_ForwardsEndpointOverride()
    {
        // An opt-in lambda.service_url / aws.service_url parameter (for example a LocalStack
        // Community Lambda endpoint) must reach the SDK client seam as a ServiceURL override.
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        await backend.StartAsync(CreateOperation(
            desiredRevision: "42",
            currentRevision: null,
            parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lambda.alias_name"] = "live",
                ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda",
                ["telemetry.connection"] = "prod-prom",
                ["lambda.service_url"] = "http://localhost:4566"
            }));

        aliasClient.LastServiceUrl.Should().Be("http://localhost:4566");
    }

    [Fact]
    public async Task StartAsync_WithoutServiceUrlParameter_LeavesEndpointOverrideUnset()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        await backend.StartAsync(CreateOperation(desiredRevision: "42", currentRevision: null));

        aliasClient.LastServiceUrl.Should().BeNull();
    }

    [Fact]
    public void CreateClient_WithServiceUrl_AppliesEndpointOverride()
    {
        using var client = AwsSdkLambdaAliasClient.CreateClient("us-east-1", "http://localhost:4566");

        // The AWS SDK treats ServiceURL and RegionEndpoint as mutually exclusive: setting an
        // explicit ServiceURL clears RegionEndpoint (mirrors AwsS3FileStorage). The override must
        // win so the client targets the emulator endpoint.
        client.Config.ServiceURL.Should().Be("http://localhost:4566/");
        client.Config.RegionEndpoint.Should().BeNull();

        // Without a pinned signing region the SDK resolves one from the ambient chain, ending in
        // EC2 instance metadata, which hangs every request inside a container.
        client.Config.AuthenticationRegion.Should().Be("us-east-1");
    }

    [Fact]
    public void CreateClient_WithoutServiceUrl_UsesDefaultRegionalEndpoint()
    {
        using var client = AwsSdkLambdaAliasClient.CreateClient("us-east-1", serviceUrl: null);

        client.Config.RegionEndpoint!.SystemName.Should().Be("us-east-1");
        string.IsNullOrEmpty(client.Config.ServiceURL).Should().BeTrue();
    }

    [UnitTest]
    public async Task StartAsync_ProgressiveCanaryRampWithStaticLambdaWeight_HonorsCurrentStepWeight()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41"
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var submission = await backend.StartAsync(CreateProgressiveRampOperation(currentStepIndex: 1));

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        aliasClient.LastUpdatedVersion.Should().Be("41");
        aliasClient.LastAdditionalVersionWeights.Should().Contain(new KeyValuePair<string, double>("42", 0.25d));
        submission.Message.Should().Contain("25%");
    }

    [UnitTest]
    public async Task StartAsync_ProgressiveCanaryRampFinalStepWithStaticLambdaWeight_RoutesAllTrafficToDesiredVersion()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41",
                AdditionalVersionWeights = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["42"] = 0.50d
                }
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var submission = await backend.StartAsync(CreateProgressiveRampOperation(currentStepIndex: 3));

        submission.Status.Should().Be(WorkflowOperationStatus.Submitted);
        aliasClient.LastUpdatedVersion.Should().Be("42");
        aliasClient.LastAdditionalVersionWeights.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ObserveAsync_ProgressiveCanaryRampWithStaticLambdaWeight_RecommendsPromotionAtCurrentStepWeight()
    {
        var aliasClient = new StubAwsLambdaAliasClient
        {
            CurrentState = new AwsLambdaAliasState
            {
                AliasName = "live",
                AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
                FunctionVersion = "41",
                AdditionalVersionWeights = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["42"] = 0.25d
                }
            }
        };
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var observation = await backend.ObserveAsync(
            CreateProgressiveRampOperation(currentStepIndex: 1, status: WorkflowOperationStatus.Reconciling));

        observation.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        observation.PromotionRecommended.Should().BeTrue();
        observation.Message.Should().Contain("25%");
    }

    private static WorkflowOperationRecord CreateProgressiveRampOperation(
        int currentStepIndex,
        WorkflowOperationStatus status = WorkflowOperationStatus.Submitted)
    {
        var stepWeights = new[] { 5, 25, 50, 100 };
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lambda.alias_name"] = "live",
            ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda",
            ["telemetry.connection"] = "prod-prom",
            ["lambda.canary_weight_percentage"] = "10",
            ["aws.lambda.canary_weight_percentage"] = "10",
            ["deployment.canary_weight_percentage"] = stepWeights[currentStepIndex].ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var operation = CreateOperation(
            desiredRevision: "42",
            currentRevision: "41",
            status: status,
            parameters: parameters);
        return operation with
        {
            Deploy = operation.Deploy! with
            {
                CanaryRamp = new CanaryRampSpec
                {
                    StepWeights = stepWeights,
                    CurrentStepIndex = currentStepIndex,
                    StepBakeDuration = TimeSpan.FromMinutes(3)
                }
            }
        };
    }

    private static DeployOperationSpec CreateSpec(
        string desiredRevision,
        IReadOnlyDictionary<string, string>? parameters = null)
        => new()
        {
            TargetId = "prod-lambda",
            TargetKind = DeployTargetKind.AwsLambda,
            Backend = "honua-gitops-aws-lambda",
            Environment = "production",
            TargetName = "honua-prod-lambda",
            ArtifactReference = "123456789012.dkr.ecr.us-east-1.amazonaws.com/honua:sha-42",
            DesiredRevision = desiredRevision,
            RequiresOutOfBandMigrations = true,
            Parameters = parameters ?? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lambda.alias_name"] = "live",
                ["target.resource_id"] = "arn:aws:lambda:us-east-1:123456789012:function:honua-prod-lambda"
            }
        };

    private static WorkflowOperationRecord CreateOperation(
        string desiredRevision,
        string? currentRevision,
        WorkflowOperationStatus status = WorkflowOperationStatus.Submitted,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        var spec = CreateSpec(desiredRevision, parameters) with
        {
            CurrentRevision = currentRevision
        };

        return new WorkflowOperationRecord
        {
            OperationId = $"deploy-{Guid.NewGuid():N}",
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentPhase = "Testing",
            Audit = new OperationAuditInfo(),
            Concurrency = new OperationConcurrencyPolicy
            {
                PartitionKey = "production:prod-lambda",
                RequiresExclusiveLease = true
            },
            Deploy = spec
        };
    }

    private sealed class StubAwsLambdaAliasClient : IAwsLambdaAliasClient
    {
        public AwsLambdaAliasState CurrentState { get; set; } = new()
        {
            AliasName = "live",
            AliasArn = "arn:aws:lambda:us-east-1:123456789012:function:honua:live",
            FunctionVersion = "1"
        };

        public string? LastUpdatedVersion { get; private set; }

        public IReadOnlyDictionary<string, double> LastAdditionalVersionWeights { get; private set; } = new Dictionary<string, double>(StringComparer.Ordinal);

        public string? LastServiceUrl { get; private set; }

        public Task<AwsLambdaAliasState> GetAliasAsync(
            string functionName,
            string aliasName,
            string? region,
            string? serviceUrl = null,
            CancellationToken cancellationToken = default)
        {
            LastServiceUrl = serviceUrl;
            return Task.FromResult(CurrentState);
        }

        public Task<AwsLambdaAliasState> UpdateAliasAsync(
            string functionName,
            string aliasName,
            string functionVersion,
            IReadOnlyDictionary<string, double>? additionalVersionWeights,
            string? region,
            string? serviceUrl = null,
            CancellationToken cancellationToken = default)
        {
            LastServiceUrl = serviceUrl;
            LastUpdatedVersion = functionVersion;
            LastAdditionalVersionWeights = additionalVersionWeights is { Count: > 0 }
                ? new Dictionary<string, double>(additionalVersionWeights, StringComparer.Ordinal)
                : new Dictionary<string, double>(StringComparer.Ordinal);
            CurrentState = CurrentState with
            {
                AliasName = aliasName,
                FunctionVersion = functionVersion,
                AdditionalVersionWeights = LastAdditionalVersionWeights
            };

            return Task.FromResult(CurrentState);
        }
    }
}
