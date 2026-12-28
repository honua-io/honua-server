// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

// Compares real serialized ops-health and ops-findings wire payloads (emitted through
// OpsObservabilityJsonContext, the serializer shared by REST and McpOpsObservabilityReader)
// against the vendored geospatial-mcp JSON Schemas.
[Protocol(TestProtocols.TestQuality)]
public sealed class OpsHealthSchemaContractTests
{
    private static readonly string[] KnownOpsHealthUndocumentedPaths =
    [
        "alertDispatch.backlogObservedAt",
        "alertDispatch.channels",
        "alertDispatch.oldestItemAgeSeconds",
        "alertDispatch.retryingCount",
        "database.cacheLookups",
        "evidencePosture",
        "geoprocessing.failedByKindLast24h",
        "geoprocessing.failedLast24h",
        "health.entries[0].outputStoreAttestation",
        "managedTargets",
        "servingLatency.clusterReplicaCount",
        "taskId",
    ];

    private static readonly string[] KnownOpsFindingsUndocumentedPaths =
    [
        "evidencePosture",
        "findings[0].observationWindow",
        "findings[0].recommendedAction.autoSafe",
        "findings[0].recommendedAction.blastRadius",
        "findings[0].requiredSourceIds",
        "findings[0].subject.protocol",
    ];

    private static readonly string[] ResourceSchemasPendingLiveCheck =
    [
        "app-template.schema.json",
        "app.schema.json",
        "artifact.schema.json",
        "deployment.schema.json",
        "map-template.schema.json",
        "map.schema.json",
        "provenance.schema.json",
        "published-service.schema.json",
        "result-package.schema.json",
        "style.schema.json",
        "theme.schema.json",
        "workspace.schema.json",
    ];

    private static readonly string[] ResourceSchemasWithLiveCheck =
    [
        "ops-findings.schema.json",
        "ops-health.schema.json",
    ];

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void OpsHealthSnapshotResponse_SerializedWithProductionContext_ConformsAndMatchesUndocumentedPathRatchet()
    {
        var snapshot = OpsHealthSchemaContractFixtures.CreateFullyPopulatedHealthSnapshot();
        var json = JsonSerializer.Serialize(
            snapshot,
            OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse);
        var payload = JObject.Parse(json);

        var schemaPath = OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-health.schema.json");
        var vendoredSchema = JSchema.Parse(File.ReadAllText(schemaPath));

        payload.IsValid(vendoredSchema, out IList<string> standardErrors);
        standardErrors.Should().BeEmpty(
            "the real OpsHealthSnapshotResponse wire payload must conform to the vendored ops-health schema");

        var undocumentedPaths = OpsHealthSchemaContractFixtures.FindUndocumentedPropertyPaths(payload, schemaPath);
        undocumentedPaths.Should().BeEquivalentTo(
            KnownOpsHealthUndocumentedPaths,
            "every undocumented field emitted by OpsHealthSnapshotResponse must be tracked in the "
            + "shrink-only ratchet allowlist until the vendored geospatial-mcp schema describes it");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task McpOpsObservabilityReader_GetOpsHealth_MatchesProductionSchemaAndRatchet()
    {
        var health = Substitute.For<IOpsHealthSnapshotService>();
        health.GetAsync(Arg.Any<CancellationToken>())
            .Returns(OpsHealthSchemaContractFixtures.CreateFullyPopulatedHealthSnapshot());
        var reader = CreateReader(health: health);

        var element = await reader.GetOpsHealthAsync(CreatePrincipal(), CancellationToken.None);
        var payload = JObject.Parse(element.GetRawText());
        var schemaPath = OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-health.schema.json");

        payload.IsValid(JSchema.Parse(File.ReadAllText(schemaPath)), out IList<string> standardErrors);
        standardErrors.Should().BeEmpty();

        var undocumentedPaths = OpsHealthSchemaContractFixtures.FindUndocumentedPropertyPaths(payload, schemaPath);
        undocumentedPaths.Should().BeEquivalentTo(KnownOpsHealthUndocumentedPaths);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void OpsHealthSnapshotResponse_WhenUnexpectedFieldAdded_StrictCheckReportsExactFieldPath()
    {
        var snapshot = OpsHealthSchemaContractFixtures.CreateFullyPopulatedHealthSnapshot();
        var json = JsonSerializer.Serialize(
            snapshot,
            OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse);
        var payload = JObject.Parse(json);
        ((JObject)payload["database"]!)["unexpectedExtraField"] = 123;

        var schemaPath = OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-health.schema.json");
        var undocumentedPaths = OpsHealthSchemaContractFixtures.FindUndocumentedPropertyPaths(payload, schemaPath);

        undocumentedPaths.Should().Contain("database.unexpectedExtraField");
        undocumentedPaths.Should().NotBeEquivalentTo(KnownOpsHealthUndocumentedPaths);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void OpsFindingsListResponse_SerializedWithProductionContext_ConformsAndMatchesUndocumentedPathRatchet()
    {
        var response = OpsHealthSchemaContractFixtures.CreateFullyPopulatedFindingsResponse();
        var json = JsonSerializer.Serialize(
            response,
            OpsObservabilityJsonContext.Default.OpsFindingsListResponse);
        var payload = JObject.Parse(json);

        var schemaPath = OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-findings.schema.json");
        var vendoredSchema = JSchema.Parse(File.ReadAllText(schemaPath));

        payload.IsValid(vendoredSchema, out IList<string> standardErrors);
        standardErrors.Should().BeEmpty(
            "the real OpsFindingsListResponse wire payload must conform to the vendored ops-findings schema");

        var undocumentedPaths = OpsHealthSchemaContractFixtures.FindUndocumentedPropertyPaths(payload, schemaPath);
        undocumentedPaths.Should().BeEquivalentTo(
            KnownOpsFindingsUndocumentedPaths,
            "every undocumented field emitted by OpsFindingsListResponse must be tracked in the "
            + "shrink-only ratchet allowlist until the vendored geospatial-mcp schema describes it");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task McpOpsObservabilityReader_GetOpsFindings_MatchesProductionSchemaAndRatchet()
    {
        var findings = Substitute.For<IOpsFindingsEvidenceSource>();
        findings.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>())
            .Returns(OpsHealthSchemaContractFixtures.CreateFindingsEvaluation());
        var reader = CreateReader(findings: findings);

        var element = await reader.GetOpsFindingsAsync(
            CreatePrincipal(),
            new McpOpsFindingsArgument(),
            CancellationToken.None);
        var payload = JObject.Parse(element.GetRawText());
        var schemaPath = OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-findings.schema.json");

        payload.IsValid(JSchema.Parse(File.ReadAllText(schemaPath)), out IList<string> standardErrors);
        standardErrors.Should().BeEmpty();

        var undocumentedPaths = OpsHealthSchemaContractFixtures.FindUndocumentedPropertyPaths(payload, schemaPath);
        undocumentedPaths.Should().BeEquivalentTo(KnownOpsFindingsUndocumentedPaths);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void VendoredResourceSchemas_AreAllEitherLiveCheckedOrExplicitlyListed()
    {
        var resourcesDir = Path.GetDirectoryName(
            OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-health.schema.json"))!;
        var actualSchemas = Directory.EnumerateFiles(resourcesDir, "*.schema.json")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var accounted = ResourceSchemasWithLiveCheck
            .Concat(ResourceSchemasPendingLiveCheck)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        actualSchemas.Should().BeEquivalentTo(
            accounted,
            "every vendored geospatial-mcp resource schema must either have a live serializer contract "
            + "test or be explicitly listed in ResourceSchemasPendingLiveCheck");
        ResourceSchemasWithLiveCheck.Intersect(ResourceSchemasPendingLiveCheck).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void PopulatedOpsHealthSnapshot_DoesNotOmitAnyDeclaredWireProperty()
    {
        var snapshot = OpsHealthSchemaContractFixtures.CreateFullyPopulatedHealthSnapshot();
        var json = JsonSerializer.Serialize(
            snapshot,
            OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse);
        var payload = JObject.Parse(json);

        payload.ContainsKey("evidencePosture").Should().BeTrue();
        ((JObject)payload["health"]!["entries"]![0]!).ContainsKey("outputStoreAttestation").Should().BeTrue();
        ((JObject)payload["servingLatency"]!).ContainsKey("clusterReplicaCount").Should().BeTrue();
        ((JObject)payload["alertDispatch"]!).ContainsKey("backlogObservedAt").Should().BeTrue();
        ((JObject)payload["alertDispatch"]!).ContainsKey("retryingCount").Should().BeTrue();
        ((JObject)payload["alertDispatch"]!).ContainsKey("oldestItemAgeSeconds").Should().BeTrue();
        ((JObject)payload["alertDispatch"]!).ContainsKey("channels").Should().BeTrue();
        ((JObject)payload["database"]!).ContainsKey("connectionPoolUtilization").Should().BeTrue();
        ((JObject)payload["database"]!).ContainsKey("cacheLookups").Should().BeTrue();
        ((JObject)payload["geoprocessing"]!).ContainsKey("failedLast24h").Should().BeTrue();
        ((JObject)payload["geoprocessing"]!).ContainsKey("failedByKindLast24h").Should().BeTrue();
        ((JObject)payload["deploy"]!["platformRelease"]!).ContainsKey("releaseVersion").Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void OpsHealthSnapshotResponse_NullDatabaseErrorRate_IsSerializedExplicitlyAndDetectedAgainstVendoredSchema()
    {
        var snapshot = OpsHealthSchemaContractFixtures.CreateHealthSnapshotWithNullErrorRate();
        var json = JsonSerializer.Serialize(
            snapshot,
            OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse);
        var payload = JObject.Parse(json);
        payload["database"]!["errorRate"]!.Type.Should().Be(
            JTokenType.Null,
            "database.errorRate must serialize explicitly as null when no samples exist");

        var schemaPath = OpsHealthSchemaContractFixtures.GetVendoredResourceSchemaPath("ops-health.schema.json");
        var vendoredSchema = JSchema.Parse(File.ReadAllText(schemaPath));
        payload.IsValid(vendoredSchema, out IList<string> errors);

        // Pin the known pre-re-vendor drift (vendored eb53989 disallows null; upstream fixed it).
        // When re-vendored, update this assertion to expect empty errors.
        errors.Should().Contain(error => error.Contains("database.errorRate", StringComparison.Ordinal));
    }

    private static McpOpsObservabilityReader CreateReader(
        IOpsHealthSnapshotService? health = null,
        IOpsFindingsEvidenceSource? findings = null)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.OpsReadPolicy)
            .Returns(AuthorizationResult.Success());

        return new McpOpsObservabilityReader(
            health ?? Substitute.For<IOpsHealthSnapshotService>(),
            findings ?? Substitute.For<IOpsFindingsEvidenceSource>(),
            Substitute.For<IOperateEventFeed>(),
            authorization,
            new ServiceCollection().BuildServiceProvider());
    }

    private static ClaimsPrincipal CreatePrincipal() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "ops-reader")], "test"));
}
