// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed partial class RemovedDeployTargetAbsenceTests
{
    private static readonly string[] ScannedRoots = ["src", "docker"];
    private static readonly string[] ProjectRoots = [".github", "docker", "eng", "scripts", "src", "tests"];
    private static readonly string[] ProjectFilePatterns = ["*.csproj", "*.props", "*.targets"];

    [ArchitectureTest]
    public void Repository_ShouldNotShipAzureFunctionsImageAssets()
    {
        var docker = Path.Join(ArchitectureTestHelpers.ResolveRepositoryRoot(), "docker");

        Directory.EnumerateFiles(docker, "Dockerfile.functions*").Should().BeEmpty();
        Directory.Exists(Path.Join(docker, "cloud", "azure-functions")).Should().BeFalse();
    }

    [ArchitectureTest]
    public void Source_ShouldNotNameAzureFunctionsOrContainerAppsFilesOrTypes()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var files = ScannedRoots
            .SelectMany(root => Directory.EnumerateFiles(Path.Join(repositoryRoot, root), "*", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path))
            .ToArray();

        files.Where(path => AzureTargetName().IsMatch(Path.GetRelativePath(repositoryRoot, path)))
            .Should().BeEmpty("no file under src/ or docker/ may be named for an Azure Functions or Container Apps deploy target");
        files.Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
            .Where(path => AzureTargetType().IsMatch(File.ReadAllText(path)))
            .Should().BeEmpty("no type under src/ may be named for an Azure Functions or Container Apps deploy target");
    }

    [ArchitectureTest]
    public void Source_ShouldNotNameSelfHostedRollingProxyFilesOrTypes()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var files = Directory.EnumerateFiles(Path.Join(repositoryRoot, "src"), "*", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .ToArray();

        files.Where(path => RollingProxyName().IsMatch(Path.GetFileName(path)))
            .Should().BeEmpty("no file under src/ may be named for the self-hosted rolling proxy deploy target");
        files.Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
            .Where(path => RollingProxyName().IsMatch(File.ReadAllText(path)))
            .Should().BeEmpty("no code under src/ may name the self-hosted rolling proxy deploy target");
    }

    [ArchitectureTest]
    public void Projects_ShouldNotReferenceTheYarpReverseProxyPackage()
    {
        var projectFiles = ProjectFiles();

        projectFiles.Should().NotBeEmpty();
        projectFiles.Where(path => File.ReadAllText(path).Contains("Yarp.ReverseProxy", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("the embedded reverse proxy package may not be referenced by any project or props file");
    }

    [ArchitectureTest]
    public void Repository_ShouldNotShipLambdaImageAssets()
    {
        var docker = Path.Join(ArchitectureTestHelpers.ResolveRepositoryRoot(), "docker");

        Directory.EnumerateFiles(docker, "Dockerfile.lambda*").Should().BeEmpty();
        Directory.Exists(Path.Join(docker, "cloud", "lambda")).Should().BeFalse();
    }

    [ArchitectureTest]
    public void Source_ShouldNotNameLambdaDeployBackendOrHostAdapterFilesOrTypes()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var files = ScannedRoots
            .SelectMany(root => Directory.EnumerateFiles(Path.Join(repositoryRoot, root), "*", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path))
            .ToArray();

        files.Where(path => LambdaTargetName().IsMatch(Path.GetFileName(path)))
            .Should().BeEmpty("no file under src/ or docker/ may be named for a Lambda deploy backend or host adapter");
        files.Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
            .Where(path => LambdaTargetCode().IsMatch(File.ReadAllText(path)))
            .Should().BeEmpty("no code under src/ may declare a Lambda deploy backend, host adapter or target kind");
    }

    [ArchitectureTest]
    public void Projects_ShouldNotReferenceLambdaPackages()
    {
        var projectFiles = ProjectFiles();

        projectFiles.Should().NotBeEmpty();
        projectFiles.Where(path => LambdaPackage().IsMatch(File.ReadAllText(path)))
            .Should().BeEmpty("no project or props file may reference the Lambda SDK or Lambda hosting packages");
    }

    [ArchitectureTest]
    public void Source_ShouldNotShipKubernetesOrArgoBackends()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var files = Directory.EnumerateFiles(Path.Join(repositoryRoot, "src"), "*", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .ToArray();

        files.Where(path => KubernetesBackendName().IsMatch(Path.GetFileName(path)))
            .Should().BeEmpty("retired Kubernetes and Argo deploy or batch backends must stay removed");
        files.Where(path => path.EndsWith(".cs", StringComparison.Ordinal))
            .Where(path => KubernetesBackendCode().IsMatch(File.ReadAllText(path)))
            .Should().BeEmpty("retired provider types and target kinds must not return to the source");
    }

    private static string[] ProjectFiles()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        return ProjectFilePatterns
            .SelectMany(pattern => Directory.EnumerateFiles(repositoryRoot, pattern, SearchOption.TopDirectoryOnly)
                .Concat(ProjectRoots.SelectMany(root => Directory.EnumerateFiles(Path.Join(repositoryRoot, root), pattern, SearchOption.AllDirectories))))
            .Where(path => !IsBuildOutput(path))
            .ToArray();
    }

    private static bool IsBuildOutput(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    [GeneratedRegex(@"Azure[-_]?(Functions|Container[-_]?Apps)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AzureTargetName();

    [GeneratedRegex(@"\b(class|record|struct|interface|enum)\s+I?Azure(Functions|ContainerApps)\w*", RegexOptions.CultureInvariant)]
    private static partial Regex AzureTargetType();

    [GeneratedRegex(@"YarpRolling|SelfHostedRolling|SelfHostedProxy|SelfHostedDeploy", RegexOptions.CultureInvariant)]
    private static partial Regex RollingProxyName();

    [GeneratedRegex(@"AwsLambda|Lambda(Alias|GitOps|TargetAddress|HostStop|Telemetry|Event|Connection)|Dockerfile\.lambda", RegexOptions.CultureInvariant)]
    private static partial Regex LambdaTargetName();

    [GeneratedRegex(@"\b(class|record|struct|interface|enum)\s+\w*(AwsLambda|Lambda(Alias|GitOps|TargetAddress|HostStop|Telemetry|Event|Connection))\w*|DeployTargetKind\.AwsLambda|\bAwsLambda\s*=", RegexOptions.CultureInvariant)]
    private static partial Regex LambdaTargetCode();

    [GeneratedRegex(@"AWSSDK\.Lambda|Amazon\.Lambda\.", RegexOptions.CultureInvariant)]
    private static partial Regex LambdaPackage();

    [GeneratedRegex(@"Kubernetes(Job|Argo|GitOps|ApiRequest)|ArgoRollouts", RegexOptions.CultureInvariant)]
    private static partial Regex KubernetesBackendName();

    [GeneratedRegex(@"\b(class|record|struct|interface|enum)\s+I?(Kubernetes(Job|Argo|GitOps|ApiRequest)|ArgoRollout)\w*|DeployTargetKind\.Kubernetes|BatchComputeTargetKind\.KubernetesJob", RegexOptions.CultureInvariant)]
    private static partial Regex KubernetesBackendCode();
}
