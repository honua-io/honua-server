// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

[Trait("Component", "Admin")]
public sealed class ComponentContractVersionsTests
{
    private const string CurrentDeclaration = """
        {
          "format": "honua.component-versions/v1",
          "component": "honua-server",
          "contractVersions": {
            "admin": "v1",
            "metadata": "metadata.honua.io/v2alpha1",
            "grpc": "v1",
            "geoservices": "2.0.0",
            "ogc": "1.0.0",
            "stac": "1.0.0"
          },
          "schemaVersions": {}
        }
        """;

    [UnitTest]
    public void EmbeddedDeclaration_DeclaresTheSixServedContracts()
    {
        var declared = ComponentVersionsDeclaration.Embedded.ContractVersions;

        declared.Keys.Should().BeEquivalentTo(new[] { "admin", "metadata", "geoservices", "ogc", "stac", "grpc" });
        declared.Should().Equal(ServedContractVersions.Current);
        ComponentVersionsDeclaration.Embedded.SchemaVersions.Should().NotContainKey("database");
    }

    [UnitTest]
    public void StartupCheck_AcceptsTheEmbeddedDeclaration()
    {
        var act = () => ContractVersionsStartupCheck.Validate(
            ComponentVersionsDeclaration.Embedded.ContractVersions,
            ServedContractVersions.Current);

        act.Should().NotThrow();
    }

    [UnitTest]
    public void ApprovalSchemas_EmbeddedDeclaration_MatchesPersistedEvidenceVersions()
    {
        var validate = () => ContractVersionsStartupCheck.ValidateApprovalSchemas(
            ComponentVersionsDeclaration.Embedded.SchemaVersions);

        validate.Should().NotThrow();
    }

    [UnitTheory]
    [InlineData("operation-initiation", false)]
    [InlineData("operation-initiation", true)]
    [InlineData("operation-human-approval", false)]
    [InlineData("operation-human-approval", true)]
    [InlineData("coordinated-release-human-approval", false)]
    [InlineData("coordinated-release-human-approval", true)]
    public void ApprovalSchemas_MissingOrStaleDeclaration_RefusesStartup(string name, bool missing)
    {
        var declared = ComponentVersionsDeclaration.Embedded.SchemaVersions.ToDictionary(
            entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        if (missing) declared.Remove(name);
        else declared[name] = "v0";

        var validate = () => ContractVersionsStartupCheck.ValidateApprovalSchemas(declared);

        validate.Should().Throw<InvalidOperationException>().WithMessage("*'" + name + "'*v1*");
    }

    [UnitTest]
    public void ServedContractVersions_ReadTheConstantsEachSurfaceOwns()
    {
        var served = ServedContractVersions.Current;

        served["admin"].Should().Be("v1");
        served["metadata"].Should().Be(Honua.Core.Features.Metadata.Domain.V2.MetadataV2Constants.ApiVersion);
        served["geoservices"].Should().Be(Honua.Protocols.GeoServices.GeoServicesContract.Version);
        served["ogc"].Should().Be(Honua.Protocols.Ogc.Common.OgcContract.Version);
        served["stac"].Should().Be(Honua.Protocols.Stac.Models.StacContract.Version);
        served["grpc"].Should().Be("v1");
    }

    [UnitTest]
    public void StartupCheck_RefusesAStaleDeclaredVersion()
    {
        var stale = ComponentVersionsDeclaration.Parse(
            CurrentDeclaration.Replace("\"geoservices\": \"2.0.0\"", "\"geoservices\": \"0.9.0\"", StringComparison.Ordinal));

        var act = () => ContractVersionsStartupCheck.Validate(stale.ContractVersions, ServedContractVersions.Current);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'geoservices' is declared as '0.9.0' but served as '2.0.0'*");
    }

    [UnitTest]
    public void StartupCheck_RefusesADeclarationMissingAServedContract()
    {
        var missing = ComponentVersionsDeclaration.Parse(
            CurrentDeclaration.Replace("\"grpc\": \"v1\",", string.Empty, StringComparison.Ordinal));

        var act = () => ContractVersionsStartupCheck.Validate(missing.ContractVersions, ServedContractVersions.Current);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'grpc' is served as 'v1' but is not declared*");
    }

    [UnitTest]
    public void StartupCheck_RefusesADeclaredContractTheServerDoesNotServe()
    {
        var extra = ComponentVersionsDeclaration.Parse(
            CurrentDeclaration.Replace("\"stac\": \"1.0.0\"", "\"stac\": \"1.0.0\", \"odata\": \"4.01\"", StringComparison.Ordinal));

        var act = () => ContractVersionsStartupCheck.Validate(extra.ContractVersions, ServedContractVersions.Current);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'odata' is declared as '4.01' but this server does not serve it*");
    }

    [UnitTest]
    public void DeclaredExportCollectionVersion_MatchesTheHonuaExtensionTheServerWrites()
    {
        ComponentVersionsDeclaration.Embedded.SchemaVersions["export-collection"]
            .Should().Be(Honua.Core.Features.Exports.ExportCollectionDocument.HonuaExtensionVersion);
    }

    [UnitTest]
    public void DeclaredSupportTelemetryVersion_MatchesTheSnapshotTheServerSends()
    {
        var declared = ComponentVersionsDeclaration.Embedded.SchemaVersions["support-telemetry"];

        SupportTelemetrySnapshotPayload.CurrentContractVersion.Should().Be($"support-telemetry.{declared}");
    }

    [UnitTest]
    public void DeclaredInspectorPaginationObserverVersion_MatchesTheExportedObserverContract()
    {
        // The certification observer's proof contract is a cross-repository interface consumed by
        // geospatial-mcp; a bump must be recorded in eng/release/component-versions.v1.json.
        using var declaration = JsonDocument.Parse(File.ReadAllText(RepositoryPaths.Resolve("eng", "release", "component-versions.v1.json")));
        var declared = declaration.RootElement.GetProperty("schemaVersions").GetProperty("inspector-pagination-observer").GetString();

        var observer = File.ReadAllText(RepositoryPaths.Resolve("tests", "mcp-certification", "inspector-pagination.mjs"));
        var exported = Regex.Match(observer, @"INSPECTOR_PAGINATION_CONTRACT = 'honua\.inspector-pagination-observer/(v\d+)'");

        exported.Success.Should().BeTrue("the observer must export its proof contract");
        declared.Should().Be(exported.Groups[1].Value);
    }

    [UnitTest]
    public void Parse_ReadsContractAndSchemaVersions()
    {
        var declaration = ComponentVersionsDeclaration.Parse(
            CurrentDeclaration.Replace("\"schemaVersions\": {}", "\"schemaVersions\": {\"diagnostic-bundle\": \"1.0\"}", StringComparison.Ordinal));

        declaration.ContractVersions.Should().HaveCount(6).And.ContainKey("grpc").WhoseValue.Should().Be("v1");
        declaration.SchemaVersions.Should().Equal(new Dictionary<string, string> { ["diagnostic-bundle"] = "1.0" });
    }

    [UnitTest]
    public void Parse_RefusesTheShapesTheReleaseResolverRefuses()
    {
        string[] invalid =
        [
            CurrentDeclaration.Replace("honua.component-versions/v1", "honua.component-versions/v2", StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"honua-server\"", "\"honua-console\"", StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"schemaVersions\": {}", "\"schemaVersions\": {\"database\": \"109\"}", StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"schemaVersions\": {}", "\"schemaVersions\": {}, \"notes\": \"x\"", StringComparison.Ordinal),
            CurrentDeclaration.Replace(",\n  \"schemaVersions\": {}", string.Empty, StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"ogc\": \"1.0.0\"", "\"ogc\": 1", StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"ogc\": \"1.0.0\"", "\"ogc\": \" 1.0.0\"", StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"ogc\": \"1.0.0\"", "\"ogc\": \"1.0.0\", \"ogc\": \"2.0.0\"", StringComparison.Ordinal),
            CurrentDeclaration.Replace("\"component\": \"honua-server\",", "\"component\": \"honua-server\", \"component\": \"honua-server\",", StringComparison.Ordinal),
        ];

        foreach (var json in invalid)
        {
            json.Should().NotBe(CurrentDeclaration);
            var act = () => ComponentVersionsDeclaration.Parse(json);
            act.Should().Throw<InvalidOperationException>(json)
                .WithMessage("eng/release/component-versions.v1.json is invalid: *");
        }
    }

    [UnitTest]
    public void GrpcPackageMajor_RefusesServicesFromMoreThanOnePackage()
    {
        var act = () => ServedContractVersions.GrpcPackageMajor(
            [Geospatial.V1.FeatureService.Descriptor, Grpc.Health.V1.Health.Descriptor]);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*span 2 proto packages*");
    }
}
