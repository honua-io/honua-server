// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Tests.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Metadata.Services;

[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.Validation)]
public sealed class MetadataCompatibilityPrevalidationServiceTests
{
    private static readonly DateTimeOffset GeneratedAt = new(2026, 5, 24, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task PrevalidateAsync_WithPersistedPackageId_LoadsSnapshotsAndEmitsActivity()
    {
        using var capture = new ActivityCapture("Honua.Core.Metadata");

        var store = new InMemoryMetadataReleasePackageStore();
        var package = BuildPackage();
        await store.CreateAsync(package);
        var service = CreateService(
            store,
            BuildGraph("dev", 41, includeField: true),
            BuildGraph("staging", 7, includeField: false));

        var report = await service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
        {
            ReleasePackageId = package.PackageId,
            TargetEnvironment = "staging",
        });

        report.Status.Should().Be(MetadataCompatibilityStatus.Blocked);
        report.ReleasePackageId.Should().Be(package.PackageId);
        report.Findings.Should().Contain(finding => finding.Code == MetadataCompatibilityCode.FieldMissing);
        capture.SingleActivity("honua.metadata.compatibility.prevalidate")
            .GetTagItem("metadata.finding.count").Should().NotBeNull();
    }

    [UnitTest]
    public async Task PrevalidateAsync_WithUnavailableTarget_ReturnsUnknownReport()
    {
        var service = CreateService(new InMemoryMetadataReleasePackageStore(), BuildGraph("dev", 41, includeField: true));

        var report = await service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
        {
            ReleasePackage = BuildPackage() with { TargetEnvironments = ["staging", "prod"] },
            TargetEnvironment = "prod",
        });

        report.Status.Should().Be(MetadataCompatibilityStatus.Unknown);
        report.CanPromote.Should().BeFalse();
        report.Findings.Should().ContainSingle(finding => finding.Code == MetadataCompatibilityCode.StateUnavailable);
    }

    [UnitTest]
    public async Task PrevalidateAsync_WithBothPackageInputs_ThrowsValidationError()
    {
        var service = CreateService(new InMemoryMetadataReleasePackageStore(), BuildGraph("dev", 41, includeField: true));

        var act = () => service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
        {
            ReleasePackageId = Guid.NewGuid(),
            ReleasePackage = BuildPackage(),
            TargetEnvironment = "staging",
        });

        var exception = await Assert.ThrowsAsync<ArgumentException>(act);
        exception.Message.Should().Contain("Exactly one of ReleasePackageId or ReleasePackage is required.");
    }

    [UnitTest]
    public async Task PrevalidateAsync_WithInvalidInlineReleasePackage_ThrowsDescriptiveArgumentException()
    {
        var service = CreateService(
            new InMemoryMetadataReleasePackageStore(),
            BuildGraph("dev", 41, includeField: true),
            BuildGraph("staging", 7, includeField: true));

        foreach (var (package, expectedSnippet) in BuildInvalidInlinePackages())
        {
            var act = () => service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
            {
                ReleasePackage = package,
                TargetEnvironment = "staging",
            });

            var exception = await Assert.ThrowsAsync<ArgumentException>(act);
            exception.Should().NotBeOfType<ArgumentNullException>();
            exception.Message.Should().Contain(expectedSnippet);
            exception.Message.Should().NotContain("affectedSemanticId");
            exception.Message.Should().NotContain("Parameter 'key'");
        }
    }

    private static (MetadataReleasePackage Package, string ExpectedSnippet)[] BuildInvalidInlinePackages()
        =>
        [
            (BuildPackage() with { Metadata = null! }, "ReleasePackage.Metadata"),
            (BuildPackage() with { Metadata = new MetadataV2ObjectMetadata { Id = "pkg.parcels", Name = "   " } }, "ReleasePackage.Metadata.Name"),
            (BuildPackage() with { SourceEnvironment = null! }, "ReleasePackage.SourceEnvironment"),
            (BuildPackage() with { Entries = [null!] }, "ReleasePackage.Entries"),
            (
                BuildPackage() with
                {
                    Entries =
                    [
                        new MetadataReleaseEntry
                        {
                            SemanticId = null!,
                            ArtifactKind = MetadataSemanticArtifactKind.Resource,
                            DesiredMetadataRevision = 41,
                        },
                    ],
                },
                "semanticId"),
            (
                BuildPackage() with
                {
                    Entries =
                    [
                        new MetadataReleaseEntry
                        {
                            SemanticId = "field.parcels.apn",
                            ArtifactKind = MetadataSemanticArtifactKind.Field,
                            DesiredMetadataRevision = 41,
                            SourceField = new MetadataBoundFieldSummary
                            {
                                SemanticId = "field.parcels.apn",
                                ParentResourceId = null!,
                                FieldName = "apn",
                            },
                        },
                    ],
                },
                "parentResourceId"),
        ];

    [UnitTest]
    public async Task PrevalidateAsync_WithTargetEnvironmentNotInPackageTargets_ReturnsBlockedReport()
    {
        var service = CreateService(
            new InMemoryMetadataReleasePackageStore(),
            BuildGraph("dev", 41, includeField: true),
            BuildGraph("production", 12, includeField: true));

        var report = await service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
        {
            ReleasePackage = BuildPackage(),
            TargetEnvironment = "production",
        });

        report.Status.Should().Be(MetadataCompatibilityStatus.Blocked);
        report.CanPromote.Should().BeFalse();
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.TargetEnvironmentNotAllowed
            && finding.Severity == MetadataCompatibilityFindingSeverity.Error
            && finding.Message.Contains("production", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task PrevalidateAsync_WithPersistedPackageAndDisallowedTarget_ReturnsBlockedReport()
    {
        var store = new InMemoryMetadataReleasePackageStore();
        var package = BuildPackage();
        await store.CreateAsync(package);
        var service = CreateService(
            store,
            BuildGraph("dev", 41, includeField: true),
            BuildGraph("production", 12, includeField: true));

        var report = await service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
        {
            ReleasePackageId = package.PackageId,
            TargetEnvironment = "production",
        });

        report.Status.Should().Be(MetadataCompatibilityStatus.Blocked);
        report.CanPromote.Should().BeFalse();
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.TargetEnvironmentNotAllowed);
    }

    [UnitTest]
    public async Task PrevalidateAsync_WithDifferentCasingOfDeclaredTargetEnvironment_AllowsPromotion()
    {
        var service = CreateService(
            new InMemoryMetadataReleasePackageStore(),
            BuildGraph("dev", 41, includeField: true),
            BuildGraph("staging", 7, includeField: true));

        var report = await service.PrevalidateAsync(new MetadataCompatibilityPrevalidationRequest
        {
            ReleasePackage = BuildPackage(),
            TargetEnvironment = "STAGING",
        });

        report.Status.Should().Be(MetadataCompatibilityStatus.Ready);
        report.CanPromote.Should().BeTrue();
    }

    private static MetadataCompatibilityPrevalidationService CreateService(
        IMetadataReleasePackageStore store,
        params MetadataV2Graph[] graphs)
        => new(
            new Honua.TestKit.TestMetadataEnvironmentSnapshotReader(graphs, GeneratedAt),
            store,
            new FakeTimeProvider(GeneratedAt),
            NullLogger<MetadataCompatibilityPrevalidationService>.Instance);

    private static MetadataReleasePackage BuildPackage()
        => new()
        {
            PackageId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "pkg.parcels",
                Name = "promote-parcels",
            },
            SourceEnvironment = "dev",
            SourceRevision = 41,
            SourceEtag = "etag-dev-41",
            TargetEnvironments = ["staging"],
            Entries =
            [
                new MetadataReleaseEntry
                {
                    SemanticId = "res.parcels",
                    ArtifactKind = MetadataSemanticArtifactKind.Resource,
                    DesiredMetadataRevision = 41,
                },
            ],
            CreatedBy = "tester",
            CreatedAt = GeneratedAt,
            UpdatedAt = GeneratedAt,
        };

    private static MetadataV2Graph BuildGraph(string environment, long revision, bool includeField)
        => new()
        {
            Environment = environment,
            Revision = revision,
            GeneratedAt = GeneratedAt,
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res.parcels", Name = "parcels" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    StorageBindingIds = ["storage.parcels"],
                    PrimaryStorageBindingId = "storage.parcels",
                    SchemaFields = includeField
                        ?
                        [
                            new MetadataV2Field
                            {
                                SemanticId = "field.parcels.apn",
                                Name = "apn",
                                Type = MetadataV2FieldType.String,
                            },
                        ]
                        : Array.Empty<MetadataV2Field>(),
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "storage.parcels", Name = "storage.parcels" },
                    ResourceId = "res.parcels",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = "shared.parcels",
                },
            ],
        };



    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
