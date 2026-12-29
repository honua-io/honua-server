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
        var scripts = new[] { AddPolicyScript("script.add-policy", "pol.read") };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.PolicyReferenceMissing &&
            finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript &&
            finding.CoveringScriptId == "script.add-policy");
        report.Findings.Should().NotContain(finding => finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch);
        report.RollbackReadiness.Classification.Should().Be(MetadataRollbackReadinessClassification.ScriptReversible);
    }

    [UnitTest]
    public void Analyze_IdentifierScriptCoversExistingFieldWithoutPrimaryRole_ReturnsCoveredFinding()
    {
        var source = Snapshot(BuildGraph("dev", 41, identifierRole: true));
        var target = Snapshot(BuildGraph("staging", 7, includeField: true, identifierRole: false));
        var scripts = new[] { AddPrimaryIdentifierRoleScript("script.add-primary-id") };

        var report = MetadataCompatibilityAnalyzer.Analyze(
            Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource)),
            source,
            target,
            scripts,
            GeneratedAt);

        report.Status.Should().Be(MetadataCompatibilityStatus.Warning);
        report.Findings.Should().ContainSingle(finding =>
            finding.Code == MetadataCompatibilityCode.IdentifierMissing &&
            finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript &&
            finding.CoveringScriptId == "script.add-primary-id");
        report.Findings.Should().NotContain(finding => finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch);
    }

    [UnitTest]
    public void Analyze_CanonicalFieldDomainChangedOrRemoved_EmitsFieldDomainMismatch()
    {
        var sourceDomain = new MetadataV2FieldDomain
        {
            Name = "status_domain",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("A"), Name = "Active" }],
        };
        var changedDomain = new MetadataV2FieldDomain
        {
            Name = "status_domain",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("B"), Name = "Blocked" }],
        };
        var baseSource = BuildGraph("dev", 41);
        var source = Snapshot(baseSource with
        {
            Resources = [baseSource.Resources[0] with { SchemaFields = [baseSource.Resources[0].SchemaFields[0] with { Domain = sourceDomain }] }],
        });
        var baseTarget = BuildGraph("staging", 7);
        var targetChanged = Snapshot(baseTarget with
        {
            Resources = [baseTarget.Resources[0] with { SchemaFields = [baseTarget.Resources[0].SchemaFields[0] with { Domain = changedDomain }] }],
        });
        var targetRemoved = Snapshot(baseTarget);
        var package = Package(Entry("res.parcels", MetadataSemanticArtifactKind.Resource));

        var changedReport = MetadataCompatibilityAnalyzer.Analyze(package, source, targetChanged, [], GeneratedAt);
        var removedReport = MetadataCompatibilityAnalyzer.Analyze(package, source, targetRemoved, [], GeneratedAt);

        changedReport.Findings.Should().ContainSingle(finding => finding.Code == MetadataCompatibilityCode.FieldDomainMismatch);
        removedReport.Findings.Should().ContainSingle(finding => finding.Code == MetadataCompatibilityCode.FieldDomainMismatch);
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

    private static MetadataDataScriptEntry AddPolicyScript(string scriptId, string policyId)
        => new()
        {
            ScriptId = scriptId,
            Kind = "sql",
            Reversible = true,
            DeclaredOperations = ["add-policy"],
            BeforeContract = new MetadataDataScriptContract
            {
                Resources =
                [
                    new MetadataScriptResourceContract
                    {
                        SemanticId = policyId,
                        SemanticKind = MetadataSemanticArtifactKind.Policy,
                        Exists = false,
                    },
                ],
            },
            AfterContract = new MetadataDataScriptContract
            {
                Resources =
                [
                    new MetadataScriptResourceContract
                    {
                        SemanticId = policyId,
                        SemanticKind = MetadataSemanticArtifactKind.Policy,
                        Exists = true,
                    },
                ],
            },
        };

    private static MetadataDataScriptEntry AddPrimaryIdentifierRoleScript(string scriptId)
        => new()
        {
            ScriptId = scriptId,
            Kind = "sql",
            Reversible = true,
            DeclaredOperations = ["mark-primary-id"],
            BeforeContract = ApnFieldContract([]),
            AfterContract = ApnFieldContract(["id.primary"]),
        };

    private static MetadataDataScriptContract ApnFieldContract(string[] semanticRoles)
        => new()
        {
            Resources =
            [
                new MetadataScriptResourceContract
                {
                    SemanticId = "res.parcels",
                    SemanticKind = MetadataSemanticArtifactKind.Resource,
                    Exists = true,
                    Fields =
                    [
                        new MetadataScriptFieldContract
                        {
                            SemanticId = "field.parcels.apn",
                            Name = "apn",
                            Exists = true,
                            Type = "string",
                            Nullable = false,
                            SemanticRoles = semanticRoles,
                        },
                    ],
                },
            ],
        };
}
