// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ControlPlaneOptionsValidatorTests
{
    private readonly ControlPlaneOptionsValidator _validator = new();

    [UnitTest]
    public void Validate_WithDefinedDeployTargetKinds_Succeeds()
    {
        foreach (var kind in Enum.GetValues<DeployTargetKind>())
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ControlPlane:DeployTargets:0:TargetId"] = $"target-{kind}",
                    ["ControlPlane:DeployTargets:0:TargetKind"] = ((int)kind).ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
                .Build();
            var options = configuration.GetSection(ControlPlaneOptions.SectionName).Get<ControlPlaneOptions>()!;

            var result = _validator.Validate(null, options);

            Assert.True(result.Succeeded, $"Expected {kind} ({(int)kind}) to succeed: {string.Join(" | ", result.Failures ?? [])}");
        }
    }

    [UnitTest]
    public void Validate_WithRetiredOrUndefinedNumericDeployTargetKind_FailsStartup()
    {
        // Retired numeric enum values (2=AzureContainerApps, 4=AzureFunctions, 5=SelfHostedRolling)
        // plus out-of-range integers bind silently in .NET configuration; startup validation must reject them.
        foreach (var retiredValue in new[] { -1, 2, 4, 5, 99 })
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ControlPlane:DeployTargets:0:TargetId"] = "removed",
                    ["ControlPlane:DeployTargets:0:TargetKind"] = retiredValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
                .Build();
            var options = configuration.GetSection(ControlPlaneOptions.SectionName).Get<ControlPlaneOptions>()!;

            var result = _validator.Validate(null, options);

            Assert.False(result.Succeeded, $"Expected undefined TargetKind={retiredValue} to fail validation.");
            Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
                failure.Contains("ControlPlane:DeployTargets:0:TargetKind", StringComparison.Ordinal) &&
                failure.Contains($"'{retiredValue}'", StringComparison.Ordinal));
        }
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
    [InlineData(BatchComputeTargetKind.KubernetesJob)]
    [InlineData(BatchComputeTargetKind.AzureBatch)]
    [Trait("Category", "Unit")]
    public void Validate_WithCustomCodeWorkloadOnNonAwsBatchBackend_FailsStartup(BatchComputeTargetKind targetKind)
    {
        // ADR-0063: custom-code (untrusted operator code) is AWS-Batch-only. Pointing a
        // custom-code workload at an on-host (LocalProcess / the KubernetesJob-family local
        // backend) or any non-AWS-Batch substrate must fail startup, not silently land.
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
    public void Validate_WithMalformedKubernetesApiServerUrl_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            Kubernetes = new KubernetesExecutionOptions
            {
                InClusterAutoDetect = false,
                ApiServerUrl = "not-a-url"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("ApiServerUrl") &&
            failure.Contains("absolute URL", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithNonHttpsKubernetesApiServerUrl_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            Kubernetes = new KubernetesExecutionOptions
            {
                InClusterAutoDetect = false,
                ApiServerUrl = "http://cluster.example.test"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("ApiServerUrl") &&
            failure.Contains("https scheme", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_WithAutoDetectDisabledAndNoApiServerUrl_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            Kubernetes = new KubernetesExecutionOptions
            {
                InClusterAutoDetect = false,
                ApiServerUrl = null
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("ApiServerUrl") &&
            failure.Contains("InClusterAutoDetect", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_WithMissingKubernetesCaBundlePath_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            Kubernetes = new KubernetesExecutionOptions
            {
                InClusterAutoDetect = false,
                ApiServerUrl = "https://cluster.example.test",
                CaBundlePath = "/this/path/does/not/exist/ca.pem"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("CaBundlePath"));
    }

    [UnitTest]
    public void Validate_WithInClusterAutoDetect_AndNoApiServerUrl_Succeeds()
    {
        var options = new ControlPlaneOptions
        {
            Kubernetes = new KubernetesExecutionOptions
            {
                InClusterAutoDetect = true,
                ApiServerUrl = null
            }
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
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

    [UnitTest]
    public void Validate_WithMissingKubernetesBearerTokenPath_ReturnsFailure()
    {
        var options = new ControlPlaneOptions
        {
            Kubernetes = new KubernetesExecutionOptions
            {
                InClusterAutoDetect = false,
                ApiServerUrl = "https://cluster.example.test",
                BearerTokenPath = "/this/path/does/not/exist/token"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("BearerTokenPath"));
    }

    [UnitTest]
    public void Validate_WithExistingKubernetesBearerTokenPath_Succeeds()
    {
        var tempFile = Path.Join(Path.GetTempPath(), $"bearer-token-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tempFile, "test-token");
        try
        {
            var options = new ControlPlaneOptions
            {
                Kubernetes = new KubernetesExecutionOptions
                {
                    InClusterAutoDetect = false,
                    ApiServerUrl = "https://cluster.example.test",
                    BearerTokenPath = tempFile
                }
            };

            var result = _validator.Validate(null, options);

            Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [UnitTest]
    public void Validate_WithEmptyKubernetesCaBundleFile_ReturnsFailure()
    {
        // An empty CA bundle silently falls back to OS trust at runtime
        // (KubernetesJobClient swallows ImportFromPemFile failures) which fails only
        // later as private-CA TLS errors. Options validation must refuse to start.
        var tempFile = Path.Join(Path.GetTempPath(), $"ca-bundle-empty-{Guid.NewGuid():N}.pem");
        File.WriteAllText(tempFile, string.Empty);
        try
        {
            var options = new ControlPlaneOptions
            {
                Kubernetes = new KubernetesExecutionOptions
                {
                    InClusterAutoDetect = false,
                    ApiServerUrl = "https://cluster.example.test",
                    CaBundlePath = tempFile
                }
            };

            var result = _validator.Validate(null, options);

            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
                failure.Contains("CaBundlePath") &&
                failure.Contains("PEM-encoded certificates", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [UnitTest]
    public void Validate_WithMalformedKubernetesCaBundleFile_ReturnsFailure()
    {
        var tempFile = Path.Join(Path.GetTempPath(), $"ca-bundle-bad-{Guid.NewGuid():N}.pem");
        File.WriteAllText(
            tempFile,
            "-----BEGIN CERTIFICATE-----\nnot-a-real-base64-encoded-cert\n-----END CERTIFICATE-----\n");
        try
        {
            var options = new ControlPlaneOptions
            {
                Kubernetes = new KubernetesExecutionOptions
                {
                    InClusterAutoDetect = false,
                    ApiServerUrl = "https://cluster.example.test",
                    CaBundlePath = tempFile
                }
            };

            var result = _validator.Validate(null, options);

            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures ?? Array.Empty<string>(), failure =>
                failure.Contains("CaBundlePath") &&
                (failure.Contains("PEM certificate bundle", StringComparison.Ordinal) ||
                 failure.Contains("PEM-encoded certificates", StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [UnitTest]
    public void Validate_WithValidKubernetesCaBundleFile_Succeeds()
    {
        var tempFile = Path.Join(Path.GetTempPath(), $"ca-bundle-ok-{Guid.NewGuid():N}.pem");
        File.WriteAllText(tempFile, CreateSelfSignedCaPem());
        try
        {
            var options = new ControlPlaneOptions
            {
                Kubernetes = new KubernetesExecutionOptions
                {
                    InClusterAutoDetect = false,
                    ApiServerUrl = "https://cluster.example.test",
                    CaBundlePath = tempFile
                }
            };

            var result = _validator.Validate(null, options);

            Assert.True(result.Succeeded, string.Join(" | ", result.Failures ?? []));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    private static string CreateSelfSignedCaPem()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=honua-test-ca",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(1));
        return cert.ExportCertificatePem() + Environment.NewLine;
    }

    private static ControlPlaneOptions BindWorkloads(Dictionary<string, string?> environmentOverrides)
    {
        var imageDefaults = new Dictionary<string, string?>
        {
            ["ControlPlane:ExecutionWorkloads:0:WorkloadId"] = "geoprocessing-local",
            ["ControlPlane:ExecutionWorkloads:0:Kind"] = "Geoprocessing",
            ["ControlPlane:ExecutionWorkloads:0:TargetKind"] = "KubernetesJob",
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
