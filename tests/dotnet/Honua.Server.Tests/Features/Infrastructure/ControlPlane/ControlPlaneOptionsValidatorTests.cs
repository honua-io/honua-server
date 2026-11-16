// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ControlPlaneOptionsValidatorTests
{
    private readonly ControlPlaneOptionsValidator _validator = new();

    [UnitTest]
    public void Validate_WithRetiredDeployAndBatchNumbers_FailsStartup()
    {
        var options = new ControlPlaneOptions
        {
            DeployTargets = [new DeployTargetOptions { TargetId = "retired", TargetKind = (DeployTargetKind)0 }],
            ExecutionWorkloads = [new ExecutionWorkloadOptions { WorkloadId = "retired", TargetKind = (BatchComputeTargetKind)0 }]
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? [], failure => failure.Contains("DeployTargets:0:TargetKind", StringComparison.Ordinal));
        Assert.Contains(result.Failures ?? [], failure => failure.Contains("ExecutionWorkloads:0:TargetKind", StringComparison.Ordinal));
    }

    [UnitTest]
    public void BatchTargetKinds_KeepPersistedNumbers_AndRetiredNameCannotBind()
    {
        Assert.Equal(1, (int)BatchComputeTargetKind.AwsBatch);
        Assert.Equal(2, (int)BatchComputeTargetKind.AzureBatch);
        Assert.Equal(3, (int)BatchComputeTargetKind.LocalProcess);
        Assert.False(Enum.IsDefined((BatchComputeTargetKind)0));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ControlPlane:ExecutionWorkloads:0:TargetKind"] = "KubernetesJob"
        }).Build();

        Assert.Throws<InvalidOperationException>(() => configuration.GetSection("ControlPlane").Get<ControlPlaneOptions>());
    }

    [UnitTest]
    public void Validate_WithCustomCodeWorkloadOnAwsBatch_Succeeds()
    {
        var options = new ControlPlaneOptions
        {
            ExecutionWorkloads =
            [
                new ExecutionWorkloadOptions
                {
                    WorkloadId = "customcode-python",
                    RuntimeProfile = "custom-code",
                    TargetKind = BatchComputeTargetKind.AwsBatch,
                    Backend = "honua-aws-batch"
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    [Theory]
    [InlineData(BatchComputeTargetKind.LocalProcess)]
    [InlineData(BatchComputeTargetKind.AzureBatch)]
    [Trait("Category", "Unit")]
    public void Validate_WithCustomCodeWorkloadOnNonAwsBatchBackend_FailsStartup(BatchComputeTargetKind targetKind)
    {
        // ADR-0063: custom-code (untrusted operator code) is AWS-Batch-only. Pointing a
        // custom-code workload at an on-host local process
        // backend or any non-AWS-Batch substrate must fail startup, not silently land.
        var options = new ControlPlaneOptions
        {
            ExecutionWorkloads =
            [
                new ExecutionWorkloadOptions
                {
                    WorkloadId = "customcode-onhost",
                    RuntimeProfile = "custom-code",
                    TargetKind = targetKind,
                    Backend = "honua-local-process"
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
            failure.Contains("custom-code", StringComparison.Ordinal) &&
            failure.Contains("AWS-Batch-only", StringComparison.Ordinal) &&
            failure.Contains("ADR-0063", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_EnvironmentWorkloadsMergedOverImageDefaults_NamesEntryThatInheritedAnotherTargetKind()
    {
        var options = BindWorkloads(new Dictionary<string, string?>
        {
            ["ControlPlane:ExecutionWorkloads:0:WorkloadId"] = "gp-batch",
            ["ControlPlane:ExecutionWorkloads:0:TargetKind"] = "AwsBatch",
            ["ControlPlane:ExecutionWorkloads:0:Backend"] = "honua-aws-batch",
            ["ControlPlane:ExecutionWorkloads:1:WorkloadId"] = "gp-local",
            ["ControlPlane:ExecutionWorkloads:1:Backend"] = "local",
        });

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        var failure = Assert.Single(result.Failures ?? []);
        Assert.Contains("ControlPlane:ExecutionWorkloads:1 (WorkloadId 'gp-local')", failure, StringComparison.Ordinal);
        Assert.Contains("TargetKind 'AwsBatch'", failure, StringComparison.Ordinal);
        Assert.Contains("ControlPlane__ExecutionWorkloads__1__TargetKind", failure, StringComparison.Ordinal);
    }

    [UnitTest]
    public void Validate_ImageDefaultWorkloads_Succeed()
    {
        var options = BindWorkloads([]);

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    [UnitTest]
    public void Validate_DisabledWorkloadWithMismatchedTargetKind_Succeeds()
    {
        var options = BindWorkloads(new Dictionary<string, string?>
        {
            ["ControlPlane:ExecutionWorkloads:0:TargetKind"] = "AwsBatch",
            ["ControlPlane:ExecutionWorkloads:0:WorkloadId"] = "",
        });

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    [UnitTest]
    public void Validate_WithNonCustomCodeWorkloadOnLocalProcess_Succeeds()
    {
        // The Batch-only gate must not touch ordinary (trusted) GP workloads, which may
        // legitimately run on the on-host LocalProcess pool.
        var options = new ControlPlaneOptions
        {
            ExecutionWorkloads =
            [
                new ExecutionWorkloadOptions
                {
                    WorkloadId = "gp-local",
                    RuntimeProfile = "gdal",
                    TargetKind = BatchComputeTargetKind.LocalProcess,
                    Backend = "honua-local-process"
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    [UnitTest]
    public void Validate_WithPublicHttpsTelemetryConnection_ReturnsSuccess()
    {
        var options = new ControlPlaneOptions
        {
            TelemetryConnections =
            [
                new DeployTelemetryConnectionOptions
                {
                    ConnectionId = "prod-prom",
                    Provider = "prometheus",
                    BaseUrl = "https://example.com",
                    QueryPath = "/api/v1/query",
                    AuthHeaderName = "Authorization",
                    AuthHeaderValue = "Bearer abc123",
                    TimeoutSeconds = 10
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    [UnitTest]
    public void Validate_WithPrivateTelemetryBaseUrl_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            TelemetryConnections =
            [
                new DeployTelemetryConnectionOptions
                {
                    ConnectionId = "prod-prom",
                    Provider = "prometheus",
                    BaseUrl = "https://127.0.0.1:9090",
                    TimeoutSeconds = 10
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("BaseUrl") &&
            failure.Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithPrivateTelemetryBaseUrl_AndAllowPrivateNetworks_ReturnsSuccess()
    {
        var options = new ControlPlaneOptions
        {
            TelemetryConnections =
            [
                new DeployTelemetryConnectionOptions
                {
                    ConnectionId = "onprem-prom",
                    Provider = "prometheus",
                    BaseUrl = "http://localhost:9090",
                    AllowPrivateNetworks = true,
                    TimeoutSeconds = 10
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, "the per-connection private-network opt-in permits an on-prem loopback Prometheus");
    }

    [UnitTest]
    public void Validate_WithDisallowedTelemetryAuthHeader_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            TelemetryConnections =
            [
                new DeployTelemetryConnectionOptions
                {
                    ConnectionId = "prod-prom",
                    Provider = "prometheus",
                    BaseUrl = "https://example.com",
                    QueryPath = "/api/v1/query",
                    AuthHeaderName = "Host",
                    AuthHeaderValue = "internal.example",
                    TimeoutSeconds = 10
                }
            ]
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("AuthHeaderName") &&
            failure.Contains("not allowed", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithCoVersionedPlatformRelease_ReturnsSuccess()
    {
        var options = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "ghcr.io/honua/server:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "ghcr.io/honua/worker:2026.07.0" }]
            }
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    [UnitTest]
    public void Validate_WithPlatformReleaseServingButNoWorkers_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "ghcr.io/honua/server:2026.07.0"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
            failure.Contains("PlatformRelease") && failure.Contains("co-version", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithPlatformReleaseWorkersButNoServing_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "ghcr.io/honua/worker:2026.07.0" }]
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
            failure.Contains("PlatformRelease") && failure.Contains("co-version", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithPlatformReleaseMissingVersion_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                ServingArtifactReference = "ghcr.io/honua/server:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "ghcr.io/honua/worker:2026.07.0" }]
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
            failure.Contains("PlatformRelease:Version"));
    }

    [UnitTest]
    public void Validate_WithoutPlatformRelease_Succeeds()
    {
        var result = _validator.Validate(null, new ControlPlaneOptions());

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
    }

    private static ControlPlaneOptions BindWorkloads(Dictionary<string, string?> environmentOverrides)
    {
        var imageDefaults = new Dictionary<string, string?>
        {
            ["ControlPlane:ExecutionWorkloads:0:WorkloadId"] = "geoprocessing-local",
            ["ControlPlane:ExecutionWorkloads:0:Kind"] = "Geoprocessing",
            ["ControlPlane:ExecutionWorkloads:0:TargetKind"] = "LocalProcess",
            ["ControlPlane:ExecutionWorkloads:0:Backend"] = "local",
            ["ControlPlane:ExecutionWorkloads:1:WorkloadId"] = "geoprocessing-aws-batch",
            ["ControlPlane:ExecutionWorkloads:1:Kind"] = "Geoprocessing",
            ["ControlPlane:ExecutionWorkloads:1:TargetKind"] = "AwsBatch",
            ["ControlPlane:ExecutionWorkloads:1:Backend"] = "honua-aws-batch",
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(imageDefaults)
            .AddInMemoryCollection(environmentOverrides)
            .Build();
        return configuration.GetSection(ControlPlaneOptions.SectionName).Get<ControlPlaneOptions>()!;
    }
}
