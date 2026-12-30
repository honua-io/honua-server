// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Metadata.Domain.V2;

public sealed partial class MetadataCompatibilityAnalyzerTests
{
    [UnitTest]
    public void Analyze_PolicyReferenceScriptCoversExistingResourceMissingPolicy_ReturnsCoveredFinding()
    {
        var baseSource = BuildGraph("dev", 41);
        var source = Snapshot(baseSource with
        {
            Resources = [baseSource.Resources[0] with { PolicyIds = ["pol.read"] }],
            Policies = [new MetadataV2Policy { Metadata = new MetadataV2ObjectMetadata { Id = "pol.read", Name = "read" } }],
        });
        var target = Snapshot(BuildGraph("staging", 7));
        var scripts = new[] { ArtifactExistenceScript("script.add-policy", "pol.read", MetadataSemanticArtifactKind.Policy) };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
        report.CanPromote.Should().BeTrue();
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.PolicyReferenceMissing &&
            finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript &&
            finding.CoveringScriptId == "script.add-policy");
        report.Findings.Should().NotContain(finding => finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch);
        report.RollbackReadiness.Classification.Should().Be(MetadataRollbackReadinessClassification.ScriptReversible);
    }

    [UnitTest]
    public void Analyze_RoleScriptCoversMissingRole_ReturnsCoveredFinding()
    {
        var role = new MetadataV2Role { Metadata = new MetadataV2ObjectMetadata { Id = "role.editor", Name = "editor" } };
        var source = Snapshot(BuildGraph("dev", 41) with { Roles = [role] });
        var target = Snapshot(BuildGraph("staging", 7));
        var scripts = new[] { ArtifactExistenceScript("script.add-role", "role.editor", MetadataSemanticArtifactKind.Role) };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("role.editor", MetadataSemanticArtifactKind.Role)),
            source,
            target,
            scripts,
            GeneratedAt);

        report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
        report.CanPromote.Should().BeTrue();
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.PolicyReferenceMissing &&
            finding.AffectedSemanticKind == MetadataSemanticArtifactKind.Role &&
            finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript &&
            finding.CoveringScriptId == "script.add-role");
    }

    [UnitTest]
    public void Analyze_NoOpPolicyScriptDoesNotCoverExistingPolicyMissingReference_RemainsBlocked()
    {
        var policy = new MetadataV2Policy { Metadata = new MetadataV2ObjectMetadata { Id = "pol.read", Name = "read" } };
        var baseSource = BuildGraph("dev", 41);
        var source = Snapshot(baseSource with
        {
            Resources = [baseSource.Resources[0] with { PolicyIds = ["pol.read"] }],
            Policies = [policy],
        });
        var target = Snapshot(BuildGraph("staging", 7) with { Policies = [policy] });
        var scripts = new[] { NoOpPolicyScript("script.noop-policy", "pol.read") };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        report.Status.Should().Be(MetadataCompatibilityStatus.Blocked);
        report.CanPromote.Should().BeFalse();
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.PolicyReferenceMissing &&
            finding.CoverageState == MetadataCompatibilityCoverageState.Uncovered);
        report.Findings.Should().NotContain(finding => finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch);
    }

    [UnitTest]
    public void Analyze_IdentifierScriptCoversExistingFieldWithoutPrimaryRole_ReturnsCoveredFinding()
    {
        var source = Snapshot(BuildGraph("dev", 41, identifierRole: true));
        var target = Snapshot(BuildGraph("staging", 7, includeField: true, identifierRole: false));
        var scripts = new[] { PrimaryIdentifierScript("script.add-primary-id", ExistingApnFieldContract([])) };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
        report.CanPromote.Should().BeTrue();
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.IdentifierMissing &&
            finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript &&
            finding.CoveringScriptId == "script.add-primary-id");
        report.Findings.Should().NotContain(finding => finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch);
    }

    [UnitTest]
    public void Analyze_IdentifierScriptClaimingMissingFieldWhenFieldExists_RemainsBlocked()
    {
        var source = Snapshot(BuildGraph("dev", 41, identifierRole: true));
        var target = Snapshot(BuildGraph("staging", 7, includeField: true, identifierRole: false));
        var scripts = new[] { PrimaryIdentifierScript("script.bad-before-missing", MissingApnFieldContract()) };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        AssertBlockedIdentifierMismatch(report);
    }

    [UnitTest]
    public void Analyze_IdentifierScriptClaimingPrimaryRoleWhenRoleMissing_RemainsBlocked()
    {
        var source = Snapshot(BuildGraph("dev", 41, identifierRole: true));
        var target = Snapshot(BuildGraph("staging", 7, includeField: true, identifierRole: false));
        var scripts = new[] { PrimaryIdentifierScript("script.bad-before-role", ExistingApnFieldContract(["id.primary"])) };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        AssertBlockedIdentifierMismatch(report);
    }

    [UnitTest]
    public void Analyze_CanonicalCodedFieldDomainChangedAddedOrRemoved_EmitsPromotableWarning()
    {
        var upperDomain = CodedDomain("A", "Active");
        var lowerDomain = CodedDomain("a", "Active");
        var otherDomain = CodedDomain("B", "Blocked");
        var package = Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource));

        var reports = new[]
        {
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", upperDomain), WithApnDomain("staging", otherDomain), [], GeneratedAt),
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", upperDomain), WithApnDomain("staging", lowerDomain), [], GeneratedAt),
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", upperDomain), WithApnDomain("staging", null), [], GeneratedAt),
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", null), WithApnDomain("staging", upperDomain), [], GeneratedAt),
        };

        foreach (var report in reports)
        {
            report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
            report.CanCreatePullRequest.Should().BeTrue();
            report.CanPromote.Should().BeTrue();
            report.Findings.Should().ContainSingle(finding =>
                finding.Code == MetadataCompatibilityCode.FieldDomainMismatch &&
                finding.CoverageState == MetadataCompatibilityCoverageState.NotApplicable);
        }
    }

    [UnitTest]
    public void Analyze_CanonicalRangeDomainAndUndefinedCodedValue_EmitsPromotableWarningWithoutThrowing()
    {
        var rangeSource = RangeDomain(0, 100);
        var rangeChanged = RangeDomain(0, 50);
        var undefinedCoded = new MetadataV2FieldDomain
        {
            Name = "status_domain",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Name = "MissingCode" }],
        };
        var package = Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource));

        var reports = new[]
        {
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", rangeSource), WithApnDomain("staging", rangeChanged), [], GeneratedAt),
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", rangeSource), WithApnDomain("staging", null), [], GeneratedAt),
            MetadataCompatibilityAnalyzer.Analyze(package, WithApnDomain("dev", undefinedCoded), WithApnDomain("staging", null), [], GeneratedAt),
        };

        foreach (var report in reports)
        {
            report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
            report.CanPromote.Should().BeTrue();
            report.Findings.Should().ContainSingle(finding =>
                finding.Code == MetadataCompatibilityCode.FieldDomainMismatch &&
                finding.CoverageState == MetadataCompatibilityCoverageState.NotApplicable);
        }
    }

    [UnitTest]
    public void Analyze_StorageLocatorChangedWithSecret_RedactsSecretAcrossFindingOutput()
    {
        const string sourceSecret = "super-secret-source-password";
        const string targetSecret = "super-secret-target-password";
        var baseSource = BuildGraph("dev", 41);
        var source = Snapshot(baseSource with
        {
            StorageBindings = [baseSource.StorageBindings[0] with { Locator = $"Host=dev.db;Password={sourceSecret}" }],
        });
        var baseTarget = BuildGraph("staging", 7);
        var target = Snapshot(baseTarget with
        {
            StorageBindings = [baseTarget.StorageBindings[0] with { Locator = $"Host=staging.db;Password={targetSecret}" }],
        });

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            [],
            GeneratedAt);

        var finding = report.Findings.Should()
            .ContainSingle(item => item.Code == MetadataCompatibilityCode.StorageLocatorChanged).Subject;
        finding.Expected.Value.Should().Be("[redacted]");
        finding.Actual.Value.Should().Be("[redacted]");
        foreach (var text in new[] { finding.Message, finding.Expected.Value, finding.Actual.Value }
            .Concat(finding.Expected.Details.Values)
            .Concat(finding.Actual.Details.Values))
        {
            text.Should().NotContain(sourceSecret);
            text.Should().NotContain(targetSecret);
        }
    }

    private static void AssertBlockedIdentifierMismatch(MetadataCompatibilityReport report)
    {
        report.Status.Should().Be(MetadataCompatibilityStatus.Blocked);
        report.CanPromote.Should().BeFalse();
        report.Findings.Should().Contain(finding =>
            finding.Code == MetadataCompatibilityCode.IdentifierMissing &&
            finding.CoverageState == MetadataCompatibilityCoverageState.Uncovered);
        report.Findings.Should().Contain(finding => finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch);
    }

    private static MetadataV2GraphSnapshot WithApnDomain(string environment, MetadataV2FieldDomain? domain)
    {
        var graph = BuildGraph(environment, environment == "dev" ? 41 : 7);
        return Snapshot(graph with
        {
            Resources = [graph.Resources[0] with { SchemaFields = [graph.Resources[0].SchemaFields[0] with { Domain = domain }] }],
        });
    }

    private static MetadataV2FieldDomain CodedDomain(string code, string name)
        => new()
        {
            Name = "status_domain",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(code), Name = name }],
        };

    private static MetadataV2FieldDomain RangeDomain(int min, int max)
        => new()
        {
            Name = "score_range",
            Type = "range",
            Range = [JsonSerializer.SerializeToElement(min), JsonSerializer.SerializeToElement(max)],
        };

    private static MetadataDataScriptEntry ArtifactExistenceScript(
        string scriptId,
        string semanticId,
        MetadataSemanticArtifactKind kind)
        => new()
        {
            ScriptId = scriptId,
            Kind = "sql",
            Reversible = true,
            DeclaredOperations = ["add-artifact"],
            BeforeContract = AbsentArtifactContract(semanticId, kind),
            AfterContract = PresentArtifactContract(semanticId, kind),
        };

    private static MetadataDataScriptEntry NoOpPolicyScript(string scriptId, string policyId)
        => new()
        {
            ScriptId = scriptId,
            Kind = "sql",
            Reversible = true,
            DeclaredOperations = ["noop-policy"],
            BeforeContract = PresentArtifactContract(policyId, MetadataSemanticArtifactKind.Policy),
            AfterContract = PresentArtifactContract(policyId, MetadataSemanticArtifactKind.Policy),
        };

    private static MetadataDataScriptContract AbsentArtifactContract(string semanticId, MetadataSemanticArtifactKind kind)
        => new()
        {
            Resources = [new MetadataScriptResourceContract { SemanticId = semanticId, SemanticKind = kind, Exists = false }],
        };

    private static MetadataDataScriptContract PresentArtifactContract(string semanticId, MetadataSemanticArtifactKind kind)
        => new()
        {
            Resources = [new MetadataScriptResourceContract { SemanticId = semanticId, SemanticKind = kind, Exists = true }],
        };

    private static MetadataDataScriptEntry PrimaryIdentifierScript(
        string scriptId,
        MetadataDataScriptContract beforeContract)
        => new()
        {
            ScriptId = scriptId,
            Kind = "sql",
            Reversible = true,
            DeclaredOperations = ["mark-primary-id"],
            BeforeContract = beforeContract,
            AfterContract = ExistingApnFieldContract(["id.primary"]),
        };

    private static MetadataDataScriptContract MissingApnFieldContract()
        => ApnResourceContract(new MetadataScriptFieldContract
        {
            SemanticId = "field.parcels.apn",
            Name = "apn",
            Exists = false,
            Type = "string",
            Nullable = false,
            SemanticRoles = [],
        });

    private static MetadataDataScriptContract ExistingApnFieldContract(string[] semanticRoles)
        => ApnResourceContract(new MetadataScriptFieldContract
        {
            SemanticId = "field.parcels.apn",
            Name = "apn",
            Exists = true,
            Type = "string",
            Nullable = false,
            SemanticRoles = semanticRoles,
        });

    private static MetadataDataScriptContract ApnResourceContract(MetadataScriptFieldContract field)
        => new()
        {
            Resources =
            [
                new MetadataScriptResourceContract
                {
                    SemanticId = "res.parcels",
                    SemanticKind = MetadataSemanticArtifactKind.Resource,
                    Exists = true,
                    Fields = [field],
                },
            ],
        };
}
