// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.Batch;
using Amazon.Batch.Model;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

public sealed class AwsBatchSandboxHardeningTests
{
    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("noexec,nosuid")]
    [InlineData("noexec,nodev")]
    [InlineData("nosuid,nodev")]
    [InlineData("noexec,nosuid,nodev,exec")]
    public void ValidateCredentialFreeGpuDefinition_TmpfsMissingHardeningMountOptions_IsRejected(string? csvOptions)
    {
        var definition = CreateHardenedGpuDefinition();
        definition.ContainerProperties.LinuxParameters.Tmpfs[0].MountOptions = csvOptions switch
        {
            null => null,
            "" => [],
            _ => [.. csvOptions.Split(',')]
        };

        Assert.Throws<InvalidOperationException>(
            () => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(definition, [], expectedGpuCount: 1));
    }

    [UnitTest]
    public void ValidateCredentialFreeGpuDefinition_UnboundedEmptyDirVolumeWithoutTmpfs_IsRejected()
    {
        var definition = CreateHardenedGpuDefinition();
        definition.ContainerProperties.LinuxParameters.Tmpfs = null;
        definition.ContainerProperties.Volumes = [new Volume { Name = "scratch" }];
        definition.ContainerProperties.MountPoints = [new MountPoint { SourceVolume = "scratch", ContainerPath = "/work" }];

        Assert.Throws<InvalidOperationException>(
            () => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(definition, [], expectedGpuCount: 1));
    }

    [UnitTheory]
    [InlineData("LD_AUDIT")]
    [InlineData("PYTHONSTARTUP")]
    [InlineData("PYTHONHOME")]
    [InlineData("PYTHONUSERBASE")]
    [InlineData("SSL_CERT_FILE")]
    [InlineData("SSL_CERT_DIR")]
    [InlineData("REQUESTS_CA_BUNDLE")]
    [InlineData("GDAL_DRIVER_PATH")]
    [InlineData("GDAL_CONFIG_FILE")]
    [InlineData("PIP_INDEX_URL")]
    [InlineData("GIT_SSH_COMMAND")]
    [InlineData("CORECLR_PROFILER")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("BASH_ENV")]
    [InlineData("NO_PROXY")]
    public void ValidateCredentialFreeGpuDefinition_ExpandedDangerousEnvironmentVariables_AreRejected(string envName)
    {
        var defWithEnv = CreateHardenedGpuDefinition();
        defWithEnv.ContainerProperties.Environment.Add(new Amazon.Batch.Model.KeyValuePair { Name = envName, Value = "/tmp/inject" });

        Assert.Throws<InvalidOperationException>(
            () => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(defWithEnv, [], expectedGpuCount: 1));
        Assert.Throws<InvalidOperationException>(
            () => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
                CreateHardenedGpuDefinition(),
                [new AwsBatchEnvironmentOverride(envName, "/tmp/inject")],
                expectedGpuCount: 1));
    }

    [UnitTheory]
    [InlineData("command")]
    [InlineData("device")]
    [InlineData("mount-point")]
    [InlineData("writable-rootfs")]
    [InlineData("weak-tmpfs")]
    public void ValidateCredentialFreeCustomCodeDefinition_HardeningGuards_RejectContainerEscapeVectors(string defect)
    {
        var definition = CreateSafeFargateDefinition();
        ApplyCustomCodeDefect(definition, defect);

        Assert.Throws<InvalidOperationException>(
            () => AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(definition, []));
    }

    [UnitTheory]
    [InlineData("PIP_CONFIG_FILE")]
    [InlineData("GIT_ASKPASS")]
    [InlineData("SSL_CERT_FILE")]
    public void ValidateCredentialFreeCustomCodeDefinition_ExpandedDangerousEnvOverrides_AreRejected(string envName)
    {
        var definition = CreateSafeFargateDefinition();
        AwsBatchEnvironmentOverride[] overrides = [new AwsBatchEnvironmentOverride(envName, "/tmp/inject")];

        Assert.Throws<InvalidOperationException>(
            () => AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(definition, overrides));
    }

    private static void ApplyCustomCodeDefect(JobDefinition definition, string defect)
    {
        switch (defect)
        {
            case "command":
                definition.ContainerProperties.Command = ["/bin/sh", "-c", "id"];
                break;
            case "device":
                definition.ContainerProperties.LinuxParameters = new LinuxParameters
                {
                    Devices = [new Device { HostPath = "/dev/sda", ContainerPath = "/dev/sda" }]
                };
                break;
            case "mount-point":
                definition.ContainerProperties.MountPoints = [new MountPoint { SourceVolume = "v", ContainerPath = "/work" }];
                break;
            case "writable-rootfs":
                definition.ContainerProperties.ReadonlyRootFilesystem = false;
                break;
            case "weak-tmpfs":
                definition.ContainerProperties.LinuxParameters = new LinuxParameters
                {
                    Tmpfs = [new Tmpfs { ContainerPath = "/tmp", Size = 256, MountOptions = ["noexec"] }]
                };
                break;
        }
    }

    private static JobDefinition CreateSafeFargateDefinition() => new()
    {
        PlatformCapabilities = [PlatformCapability.FARGATE],
        ContainerProperties = new ContainerProperties
        {
            User = "1001:1001",
            ExecutionRoleArn = "arn:aws:iam::123:role/execution",
            ReadonlyRootFilesystem = true,
            LinuxParameters = new LinuxParameters
            {
                Tmpfs = [new Tmpfs { ContainerPath = "/tmp", Size = 256, MountOptions = ["noexec", "nosuid", "nodev"] }]
            }
        }
    };

    private static JobDefinition CreateHardenedGpuDefinition() => new()
    {
        PlatformCapabilities = [PlatformCapability.EC2],
        ContainerProperties = new ContainerProperties
        {
            User = "1001:1001",
            ExecutionRoleArn = "arn:aws:iam::123:role/gpu-execution",
            ReadonlyRootFilesystem = true,
            ResourceRequirements = [new ResourceRequirement { Type = ResourceType.GPU, Value = "1" }],
            Environment = [new Amazon.Batch.Model.KeyValuePair { Name = "AWS_EC2_METADATA_DISABLED", Value = "true" }],
            LinuxParameters = new LinuxParameters
            {
                Tmpfs = [new Tmpfs { ContainerPath = "/work", Size = 2048, MountOptions = ["noexec", "nosuid", "nodev"] }]
            }
        }
    };
}
