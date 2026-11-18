// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class PluginTargetFrameworkTests
{
    [ArchitectureTest]
    public void PluginAndCustomCodeProjects_UseTheServerFrameworkOnly()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        PluginPackagesFollowTheServer(root);
        CustomCodeProjectsTargetNet11(root);
        CertificationConsumersTargetNet11(root);
    }

    private static void PluginPackagesFollowTheServer(string root)
    {
        var props = File.ReadAllText(Path.Join(root, "Directory.Build.props"));
        props.Should().Contain(
            "<HonuaPluginTargetFrameworks Condition=\"'$(HonuaPluginTargetFrameworks)' == ''\">$(HonuaTargetFramework)</HonuaPluginTargetFrameworks>");
        props.Should().NotContain("net10.0;$(HonuaTargetFramework)");

        File.ReadAllText(Path.Join(root, "src", "Honua.Core", "Core", "Honua.Core.csproj"))
            .Should().NotContain("ZstdSharp");
    }

    private static void CustomCodeProjectsTargetNet11(string root)
    {
        foreach (var relative in new[]
        {
            "docker/worker-customcode-dotnet/harness/Directory.Build.props",
            "docker/worker-customcode-dotnet/harness/src/Honua.CustomCode.Sdk/Honua.CustomCode.Sdk.csproj",
            "docker/worker-customcode-dotnet/harness/src/Honua.CustomCode.Harness/Honua.CustomCode.Harness.csproj",
            "docker/worker-customcode-dotnet/harness/samples/BufferTool/BufferTool.csproj",
            "docker/worker-customcode-dotnet/harness/samples/RasterTool/RasterTool.csproj",
            "src/Honua.Geoprocessing/Cli/Templates/gp-dotnet/process/SummaryTool.csproj",
            "src/Honua.Geoprocessing/Cli/Templates/gp-dotnet/tests/SummaryTool.Tests/SummaryTool.Tests.csproj",
        })
        {
            File.ReadAllText(Path.Join(root, relative))
                .Should().Contain("<TargetFramework>net11.0</TargetFramework>", relative);
        }

        var dockerfile = File.ReadAllText(Path.Join(root, "docker/worker-customcode-dotnet/Dockerfile"));
        dockerfile.Should().Contain("dotnet/sdk:11.0.100-resolute@");
        dockerfile.Should().Contain("DOTNET_SDK_CHANNEL=11.0");
        dockerfile.Should().NotContain("net10.0");
    }

    private static void CertificationConsumersTargetNet11(string root)
    {
        foreach (var relative in new[]
        {
            ".github/workflows/ci.yml",
            ".github/workflows/nuget-publish.yml",
            "scripts/ci/run-sdk-release-certification.sh",
            "scripts/ci/run-sdk-server-compatibility.sh",
        })
        {
            var text = File.ReadAllText(Path.Join(root, relative));
            text.Should().NotContain("framework net10.0", relative);
            text.Should().NotContain("for framework in net10.0", relative);
        }
    }
}
