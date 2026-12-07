// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Migration.Services;
using Honua.Plugins;
using Honua.Server.Features.Infrastructure.Validation;
using Honua.Server.Features.Operations.Status;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Startup;

public sealed class AotSuppressionAuditTests
{
    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void HonuaServerProject_NativeAotAndJsonReflectionSwitch_ArePreserved()
    {
        var projectPath = RepositoryPaths.Resolve("src", "Honua.Server", "Honua.Server.csproj");
        var document = XDocument.Load(projectPath);

        GetPropertyValue(document, "PublishAot").Should().Be("true");
        GetPropertyValue(document, "JsonSerializerIsReflectionEnabledByDefault").Should().Be("false");
        var noWarnCodes = (GetPropertyValue(document, "NoWarn") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        noWarnCodes.Should().NotContain(
            code => code.StartsWith("IL2", StringComparison.OrdinalIgnoreCase)
                || code.StartsWith("IL3", StringComparison.OrdinalIgnoreCase),
            "publish-root IL2xxx/IL3xxx AOT and trim warnings must never be blanket-suppressed");
        var nonFatalTrimCodes = (GetPropertyValue(document, "WarningsNotAsErrors") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(code => code.StartsWith("IL", StringComparison.OrdinalIgnoreCase));
        nonFatalTrimCodes.Should().Equal(
            ["IL2104", "IL3053"],
            "only the per-package summaries of third-party trim and AOT warnings may stay non-fatal");
    }

    [UnitTest]
    public void ShippedProjects_NoWarn_SuppressesNoTrimOrAotCode()
    {
        var suppressing = Directory.EnumerateFiles(RepositoryPaths.Resolve("src"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => XDocument.Load(path).Descendants()
                .Where(element => element.Name.LocalName == "NoWarn")
                .SelectMany(element => element.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Any(code => code.StartsWith("IL2", StringComparison.OrdinalIgnoreCase)
                    || code.StartsWith("IL3", StringComparison.OrdinalIgnoreCase)))
            .Select(path => Path.GetRelativePath(RepositoryPaths.Resolve("src"), path));

        suppressing.Should().BeEmpty("the Native AOT publish of the server reports trim and AOT warnings for every assembly it compiles");
    }

    [UnitTest]
    public void NativeAotPublish_PackageTrimWarnings_AreLimitedToTheReviewedPackages()
    {
        var allowList = File.ReadAllLines(
                RepositoryPaths.Resolve("src", "Honua.Server", "aot-package-trim-warning-allowlist.txt"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'));

        allowList.Should().BeEquivalentTo(
            [
                "Asp.Versioning.Http", "Grpc.AspNetCore.Server.Reflection", "Microsoft.IO.RecyclableMemoryStream",
                "Newtonsoft.Json", "Parquet", "Serilog",
            ],
            "a new package with trim warnings needs its run-time paths reviewed on the AOT image first");
        File.ReadAllText(RepositoryPaths.Resolve("docker", "Dockerfile.aot")).Should().Contain(
            "check-aot-package-trim-warnings.sh /tmp/aot-publish.log src/Honua.Server/aot-package-trim-warning-allowlist.txt");
        File.ReadAllText(RepositoryPaths.Resolve(".github", "workflows", "ci.yml")).Should().Contain(
            "check-aot-package-trim-warnings.sh src/Honua.Server/aot-publish.log src/Honua.Server/aot-package-trim-warning-allowlist.txt");
    }

    [UnitTest]
    public void AotVerificationPublishes_UseTheDefaultImageProfile()
    {
        var defaultImageProperties = DefaultAotImagePublishProperties();
        var ciWorkflow = File.ReadAllText(RepositoryPaths.Resolve(".github", "workflows", "ci.yml"));
        var prePrCheck = File.ReadAllText(RepositoryPaths.Resolve("scripts", "ci", "pre-pr-check.sh"));
        var verificationPublishes = new Dictionary<string, string>
        {
            ["ci.yml AOT Build Verification"] = TextBetween(ciWorkflow, "- name: Publish AOT", "- name: Check package trim and AOT warnings"),
            ["pre-pr-check.sh AOT build"] = TextBetween(prePrCheck, "Testing AOT build", "-o ./publish"),
        };

        defaultImageProperties.Should().Contain("-p:HonuaStoreProfile=postgis").And.Contain("-p:InvariantGlobalization=true");
        foreach (var (verification, publish) in verificationPublishes)
        {
            defaultImageProperties.Should().AllSatisfy(property => publish.Should().Contain(
                property,
                $"{verification} must publish the default image's package closure, which the allow-list is reviewed for"));
        }
    }

    private static List<string> DefaultAotImagePublishProperties()
    {
        var dockerfile = File.ReadAllText(RepositoryPaths.Resolve("docker", "Dockerfile.aot"));
        var publishRun = dockerfile[dockerfile.IndexOf("ARG AOT_PUBLISH_MAX_ATTEMPTS", StringComparison.Ordinal)..];
        var profileArgumentList = Regex.Match(publishRun, @"set -- (""-p:HonuaStoreProfile=[^\n]*?) &&").Groups[1].Value;
        var postgisOnlyArgument = Regex.Match(publishRun, @"= postgis \](?: && \[ ""\$\{HONUA_INCLUDE_SQLSERVER:-false\}"" = false \])?; then set -- ""\$@"" (""-p:[^""]+"")").Groups[1].Value;
        var quotedPropertyWithDefault = @"""-p:(?<name>\w+)=(?:\$\{\w+:-(?<value>[^}]+)\}|(?<value>[^""$]+))""";

        return Regex.Matches($"{profileArgumentList} {postgisOnlyArgument}", quotedPropertyWithDefault)
            .Select(match => $"-p:{match.Groups["name"].Value}={match.Groups["value"].Value}")
            .ToList();
    }

    private static string TextBetween(string text, string start, string end)
    {
        var startIndex = text.IndexOf(start, StringComparison.Ordinal);
        startIndex.Should().BeGreaterThanOrEqualTo(0, $"'{start}' marks the AOT publish");
        var endIndex = text.IndexOf(end, startIndex, StringComparison.Ordinal);
        endIndex.Should().BeGreaterThan(startIndex, $"'{end}' ends the AOT publish");
        return text[startIndex..endIndex];
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void DockerfileAot_PostgisProfile_PreservesSkiaNonRootAndInvariantGlobalization()
    {
        var dockerfilePath = RepositoryPaths.Resolve("docker", "Dockerfile.aot");
        var content = File.ReadAllText(dockerfilePath);

        content.Should().Contain("HonuaUseSkiaNoDependencies=true");
        content.Should().Contain("USER 1654");
        ExtractStage(content, "chiseled-base-postgis")
            .Should().Contain("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=true");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void AddPluginOptions_WithReflectionJsonDisabled_BindsAndValidatesOptions()
    {
        var services = new ServiceCollection();
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Plugins:audit-plugin:MaxItems"] = "42",
            ["Plugins:audit-plugin:Mode"] = "strict",
        });

        services.AddPluginOptions<AuditPluginOptions>(configuration, "audit-plugin");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AuditPluginOptions>>().Value;

        options.MaxItems.Should().Be(42);
        options.Mode.Should().Be("strict");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void AddPluginOptions_MissingRequiredProperty_ThrowsOptionsValidationException()
    {
        var services = new ServiceCollection();
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Plugins:audit-plugin:MaxItems"] = "10",
        });

        services.AddPluginOptions<AuditPluginOptions>(configuration, "audit-plugin");

        using var provider = services.BuildServiceProvider();
        var resolve = () => provider.GetRequiredService<IOptions<AuditPluginOptions>>().Value;

        resolve.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void MigrationReadinessArtifactHashJsonContext_ProvidesSourceGeneratedTypeInfo()
    {
        var context = MigrationReadinessArtifactHashJsonContext.Default;

        context.MigrationSourceInventoryArtifact.Should().NotBeNull();
        context.MigrationManifestArtifact.Should().NotBeNull();
        context.MigrationParityEvidenceArtifact.Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void GeoJsonArtifactCodecAndReprojection_UseReflectionFreeSystemTextJson()
    {
        string[] files =
        [
            RepositoryPaths.Resolve("src", "Honua.Geoprocessing", "Core", "Features", "Geoprocessing", "Execution", "GeoJsonArtifactCodec.cs"),
            RepositoryPaths.Resolve("src", "Honua.Geoprocessing", "Core", "Features", "Geoprocessing", "Execution", "FeatureCollectionArtifact.cs"),
            RepositoryPaths.Resolve("src", "Honua.Geoprocessing", "Core", "Features", "Geoprocessing", "Execution", "BoundedArtifactWriter.cs"),
            RepositoryPaths.Resolve("src", "Honua.Protocols", "GeoServices", "GPServer", "GPServerOutputReprojection.cs"),
        ];

        foreach (var path in files)
        {
            var source = File.ReadAllText(path);
            source.Should().NotContain("Newtonsoft.Json", path);
            source.Should().NotContain("GeoJsonReader", path);
            source.Should().NotContain("GeoJsonWriter", path);
        }
    }

    [UnitTest]
    public void TrimSafeDataAnnotationValidator_ValidatesRequiredRangeAndCustomRules()
    {
        var validResults = new List<ValidationResult>();
        TrimSafeDataAnnotationValidator.TryValidate(
            new AuditPluginOptions { MaxItems = 42, Mode = "strict" },
            validResults).Should().BeTrue();
        validResults.Should().BeEmpty();

        var invalidResults = new List<ValidationResult>();
        TrimSafeDataAnnotationValidator.TryValidate(
            new AuditPluginOptions { MaxItems = 0, Mode = string.Empty },
            invalidResults).Should().BeFalse();
        invalidResults.Should().HaveCount(2);
    }

    [UnitTest]
    public void ControlPlaneRetentionOptionsValidator_RejectsOutOfRangeDurations()
    {
        var validator = new ControlPlaneRetentionOptionsValidator();

        validator.Validate(null, new ControlPlaneRetentionOptions()).Succeeded.Should().BeTrue();
        validator.Validate(null, new ControlPlaneRetentionOptions { Proposals = TimeSpan.FromSeconds(10) })
            .Failed.Should().BeTrue();
        validator.Validate(null, new ControlPlaneRetentionOptions { WorkflowRuns = TimeSpan.FromDays(4000) })
            .Failed.Should().BeTrue();
    }

    [UnitTest]
    public void OperateSloOptionsValidator_RejectsOutOfRangeAvailabilityTargets()
    {
        var validator = new OperateSloOptionsValidator();

        validator.Validate(null, new OperateSloOptions()).Succeeded.Should().BeTrue();
        validator.Validate(null, new OperateSloOptions { Availability = new AvailabilityOptions { Target = 1.5 } })
            .Failed.Should().BeTrue();
        validator.Validate(null, new OperateSloOptions { Availability = new AvailabilityOptions { RollingWindowSeconds = 0 } })
            .Failed.Should().BeTrue();
    }

    private static string? GetPropertyValue(XDocument document, string propertyName)
        => document.Descendants(propertyName).FirstOrDefault()?.Value.Trim();

    private static string ExtractStage(string dockerfile, string stageAlias)
    {
        var marker = $"AS {stageAlias}";
        var start = dockerfile.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"stage '{stageAlias}' must exist in Dockerfile.aot");

        var nextStage = dockerfile.IndexOf("\nFROM ", start + marker.Length, StringComparison.Ordinal);
        return nextStage < 0 ? dockerfile[start..] : dockerfile[start..nextStage];
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class AuditPluginOptions
    {
        [Range(1, 1000)]
        public int MaxItems { get; set; }

        [Required]
        public string Mode { get; set; } = string.Empty;
    }
}
