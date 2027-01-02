// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed class McpPlatformOpsToolTests
{
    [UnitTest]
    public async Task PlatformReleaseStatusTool_Invoke_ReturnsReaderPayload()
    {
        var reader = new FakePlatformOpsReader();
        var context = BuildContext(reader);
        var tool = new PlatformReleaseStatusTool(NullLogger<PlatformReleaseStatusTool>.Instance);

        var result = await tool.InvokeAsync(context, Json("{}"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.StructuredContent!.Value.GetProperty("releaseDeclared").GetBoolean().Should().BeTrue();
        reader.PlatformReleaseStatusCalls.Should().Be(1);
        reader.LastPrincipal.Should().BeSameAs(context.User);
    }

    [UnitTest]
    public async Task DeployOperationsTool_Invoke_PassesFiltersToReader()
    {
        var reader = new FakePlatformOpsReader();
        var context = BuildContext(reader);
        var tool = new DeployOperationsTool(NullLogger<DeployOperationsTool>.Instance);
        var arguments = Json(
            """
            {
              "operationId": "op-1",
              "status": "Submitted",
              "kind": "Deploy",
              "page": 2,
              "pageSize": 25
            }
            """);

        var result = await tool.InvokeAsync(context, arguments, CancellationToken.None);

        result.IsError.Should().BeFalse();
        reader.DeployOperationsArgument.Should().NotBeNull();
        reader.DeployOperationsArgument!.OperationId.Should().Be("op-1");
        reader.DeployOperationsArgument.Status.Should().Be("Submitted");
        reader.DeployOperationsArgument.Kind.Should().Be("Deploy");
        reader.DeployOperationsArgument.Page.Should().Be(2);
        reader.DeployOperationsArgument.PageSize.Should().Be(25);
    }

    [UnitTheory]
    [InlineData("RequiresApproval", "AwaitingApproval")]
    [InlineData("requiresapproval", "AwaitingApproval")]
    [InlineData("AwaitingApproval", "AwaitingApproval")]
    [InlineData("Failed", "Failed")]
    public async Task DeployOperationsTool_Invoke_AcceptsTheHandleApprovalName(string status, string expected)
    {
        var reader = new FakePlatformOpsReader();
        var tool = new DeployOperationsTool(NullLogger<DeployOperationsTool>.Instance);

        var result = await tool.InvokeAsync(BuildContext(reader), Json($$"""{"status":"{{status}}"}"""), CancellationToken.None);

        result.IsError.Should().BeFalse();
        reader.DeployOperationsArgument!.Status.Should().Be(expected);
    }

    [UnitTest]
    public void DeployOperationsTool_StatusSchema_AdvertisesBothApprovalNames()
    {
        var status = new DeployOperationsTool(NullLogger<DeployOperationsTool>.Instance).Describe()
            .InputSchema.GetProperty("properties").GetProperty("status");

        status.GetProperty("enum").EnumerateArray().Select(value => value.GetString())
            .Should().Contain(["AwaitingApproval", "RequiresApproval"], "a schema-driven client may send either name");
        status.GetProperty("description").GetString().Should().Contain("accepted as AwaitingApproval");
    }

    [UnitTest]
    public async Task SupportedOperationKindsTool_Invoke_ReturnsLiveReaderPayload()
    {
        var reader = new FakePlatformOpsReader();
        var context = BuildContext(reader);
        var tool = new SupportedOperationKindsTool(NullLogger<SupportedOperationKindsTool>.Instance);

        var result = await tool.InvokeAsync(context, Json("{}"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.StructuredContent.Should().NotBeNull();
        var payload = result.StructuredContent!.Value;
        payload.GetProperty("supportedKinds")
            .EnumerateArray()
            .Select(element => element.GetString())
            .Should()
            .Equal("AdminConfigChange", "Deploy", "Geoprocess", "MetadataRelease");
        var structured = JToken.Parse(payload.GetRawText());
        var text = JToken.Parse(result.Content.Single().Text!);
        JToken.DeepEquals(text, structured).Should().BeTrue();
        var schema = JSchema.Parse(tool.Describe().OutputSchema!.Value.GetRawText());
        structured.IsValid(schema, out IList<string> errors).Should().BeTrue(string.Join("; ", errors));
        reader.SupportedOperationKindsCalls.Should().Be(1);
        reader.LastPrincipal.Should().BeSameAs(context.User);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("deploy_operations", "deploy_operations_result_posture.json")]
    [InlineData("platform_release_status", "platform_release_status_result_null_serving.json")]
    [InlineData("platform_release_status", "platform_release_status_result_null_execution.json")]
    public async Task PlatformOperationTool_Invoke_PreservesCanonicalResultsInBothChannels(string toolName, string fixture)
    {
        var root = Path.Join(AppContext.BaseDirectory, "ConformanceSchemas");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Join(root, "fixtures", "tools", toolName, fixture)));
        var payload = document.RootElement.GetProperty("inputs").Clone();
        var context = BuildContext(new FakePlatformOpsReader { ResultOverride = payload });
        IMcpTool tool = toolName == "deploy_operations"
            ? new DeployOperationsTool(NullLogger<DeployOperationsTool>.Instance)
            : new PlatformReleaseStatusTool(NullLogger<PlatformReleaseStatusTool>.Instance);

        var result = await tool.InvokeAsync(context, Json("{}"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var expected = JToken.Parse(payload.GetRawText());
        var live = JSchema.Parse(tool.Describe().OutputSchema!.Value.GetRawText());
        var reference = JSchema.Parse(await File.ReadAllTextAsync(
            Path.Join(root, "geospatial-mcp", "tools", $"{toolName}.result.schema.json")));
        var channels = new[] { result.StructuredContent!.Value.GetRawText(), result.Content.Single().Text! };
        foreach (var actual in channels.Select(JToken.Parse))
        {
            JToken.DeepEquals(actual, expected).Should().BeTrue();
            actual.IsValid(live, out IList<string> liveErrors).Should().BeTrue(string.Join("; ", liveErrors));
            actual.IsValid(reference, out IList<string> referenceErrors).Should().BeTrue(string.Join("; ", referenceErrors));
        }
    }

    [UnitTest]
    public async Task ProposeRollbackTool_Invoke_PassesArgumentsAndReturnsProposal()
    {
        var reader = new FakePlatformOpsReader();
        var context = BuildContext(reader);
        var tool = new ProposeRollbackTool(NullLogger<ProposeRollbackTool>.Instance);
        var arguments = Json(
            """
            {
              "targetId": "serving-us-west",
              "toRevision": "rev-9",
              "reason": "SLO regression",
              "idempotencyKey": "rb-1",
              "parameterOverrides": { "activePort": "5102" }
            }
            """);

        var result = await tool.InvokeAsync(context, arguments, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.StructuredContent!.Value.GetProperty("proposalId").GetString().Should().Be("proposal-1");
        reader.RollbackArgument.Should().NotBeNull();
        reader.RollbackArgument!.TargetId.Should().Be("serving-us-west");
        reader.RollbackArgument.ToRevision.Should().Be("rev-9");
        reader.RollbackArgument.Reason.Should().Be("SLO regression");
        reader.RollbackArgument.IdempotencyKey.Should().Be("rb-1");
        reader.RollbackArgument.ParameterOverrides.Should().Contain("activePort", "5102");
    }

    [UnitTest]
    public void ProposePlatformReleaseConvergenceTool_Describe_AdvertisesOptionalTargetVersion()
    {
        var descriptor = new ProposePlatformReleaseConvergenceTool(
            NullLogger<ProposePlatformReleaseConvergenceTool>.Instance).Describe();

        var properties = descriptor.InputSchema.GetProperty("properties");
        var targetVersion = properties.GetProperty("targetVersion");
        targetVersion.GetProperty("type").GetString().Should().Be("string");
        targetVersion.GetProperty("maxLength").GetInt32().Should().Be(128);
        descriptor.InputSchema.TryGetProperty("required", out _).Should().BeFalse("targetVersion is optional");
        descriptor.InputSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        var output = descriptor.OutputSchema!.Value.GetProperty("properties");
        output.TryGetProperty("code", out _).Should().BeTrue();
        output.TryGetProperty("declaredVersion", out _).Should().BeTrue();
        output.TryGetProperty("servingArtifactReference", out _).Should().BeTrue();
        output.TryGetProperty("isCoVersioned", out _).Should().BeTrue();
    }

    [UnitTest]
    public async Task ProposePlatformReleaseConvergenceTool_Invoke_PassesTargetVersionAndReturnsTypedMismatch()
    {
        var reader = new FakePlatformOpsReader();
        var context = BuildContext(reader);
        var tool = new ProposePlatformReleaseConvergenceTool(NullLogger<ProposePlatformReleaseConvergenceTool>.Instance);

        var result = await tool.InvokeAsync(context, Json("""{"targetVersion":"2026.1-rc.9"}"""), CancellationToken.None);

        result.IsError.Should().BeTrue("nothing was proposed");
        reader.ConvergenceArgument!.TargetVersion.Should().Be("2026.1-rc.9");
        var content = result.StructuredContent!.Value;
        content.GetProperty("outcome").GetString().Should().Be("rejected");
        content.GetProperty("code").GetString().Should().Be("platform_release_version_mismatch");
        content.GetProperty("declaredVersion").GetString().Should().Be("2026.1-rc.3");
        content.GetProperty("isCoVersioned").GetBoolean().Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("ProposalCreated")]
    [InlineData("completed")]
    [InlineData("partial")]
    [InlineData("Indeterminate")]
    public async Task ProposePlatformReleaseConvergenceTool_Invoke_FiledOrUnknown_IsNoError(string outcome)
        => (await ProposeConvergenceAsync(outcome)).IsError.Should().BeFalse();

    [UnitTheory]
    [InlineData("Blocked")]
    [InlineData("Failed")]
    [InlineData("unavailable")]
    public async Task ProposePlatformReleaseConvergenceTool_Invoke_NothingFiled_IsAnError(string outcome)
        => (await ProposeConvergenceAsync(outcome)).IsError.Should().BeTrue();

    [UnitTest]
    public void OpsHealthAndFindingsTools_SayThatTheyReadNoLayer()
    {
        new OpsHealthTool(NullLogger<OpsHealthTool>.Instance).Describe().Description.Should()
            .Contain("reads no layer").And.Contain("honua_query_features").And.NotContain("Mirrors");
        new OpsFindingsTool(NullLogger<OpsFindingsTool>.Instance).Describe().Description.Should()
            .Contain("no longer match its table").And.Contain("no feature is read").And.NotContain("Mirrors");
    }

    [UnitTest]
    public void ProposeDeployPlanTool_DescribesReadOnlyPreview_AndOmitsProposalOnlyFields()
    {
        var descriptor = new ProposeDeployPlanTool(NullLogger<ProposeDeployPlanTool>.Instance).Describe();

        descriptor.Description.Should().Contain("Read-only preview")
            .And.Contain("Does not create a proposal");
        var properties = descriptor.InputSchema.GetProperty("properties");
        properties.TryGetProperty("targetId", out _).Should().BeTrue();
        properties.TryGetProperty("desiredRevision", out _).Should().BeTrue();
        properties.TryGetProperty("currentRevision", out _).Should().BeTrue();
        properties.TryGetProperty("reason", out _).Should().BeFalse();
        properties.TryGetProperty("idempotencyKey", out _).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("""{"targetId":"api","desiredRevision":"rev-2","reason":"unused"}""")]
    [InlineData("""{"targetId":"api","desiredRevision":"rev-2","idempotencyKey":"unused"}""")]
    public async Task ProposeDeployPlanTool_RejectsUnusedProposalArguments(string arguments)
    {
        var tool = new ProposeDeployPlanTool(NullLogger<ProposeDeployPlanTool>.Instance);
        var act = () => tool.InvokeAsync(BuildContext(new FakePlatformOpsReader()), Json(arguments), CancellationToken.None);

        await act.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingValidationException>();
    }

    private static async Task<McpToolsCallResult> ProposeConvergenceAsync(string outcome)
    {
        var context = BuildContext(new FakePlatformOpsReader { ConvergenceOutcome = outcome });
        var tool = new ProposePlatformReleaseConvergenceTool(NullLogger<ProposePlatformReleaseConvergenceTool>.Instance);

        return await tool.InvokeAsync(context, Json("{}"), CancellationToken.None);
    }

    private static DefaultHttpContext BuildContext(IMcpPlatformOpsReader reader)
    {
        var services = new ServiceCollection();
        services.AddSingleton(reader);
        var provider = services.BuildServiceProvider();

        return new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "mcp-test")],
                "Test"))
        };
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class FakePlatformOpsReader : IMcpPlatformOpsReader
    {
        public JsonElement? ResultOverride { get; init; }

        public string ConvergenceOutcome { get; init; } = "rejected";

        public int PlatformReleaseStatusCalls { get; private set; }

        public int SupportedOperationKindsCalls { get; private set; }

        public ClaimsPrincipal? LastPrincipal { get; private set; }

        public McpDeployOperationsArgument? DeployOperationsArgument { get; private set; }

        public McpProposeRollbackArgument? RollbackArgument { get; private set; }

        public Task<JsonElement> GetPlatformReleaseStatusAsync(
            ClaimsPrincipal principal,
            CancellationToken cancellationToken)
        {
            LastPrincipal = principal;
            PlatformReleaseStatusCalls++;
            return Task.FromResult(ResultOverride ?? Json("""{"releaseDeclared":true,"isCoVersioned":true,"serving":[],"execution":[],"skewedIds":[]}"""));
        }

        public Task<JsonElement> GetDeployOperationsAsync(
            ClaimsPrincipal principal,
            McpDeployOperationsArgument argument,
            CancellationToken cancellationToken)
        {
            LastPrincipal = principal;
            DeployOperationsArgument = argument;
            return Task.FromResult(ResultOverride ?? Json("""{"items":[],"page":1,"pageSize":50,"totalCount":0,"hasMore":false}"""));
        }

        public Task<McpSupportedOperationKindsOutput> GetSupportedOperationKindsAsync(
            ClaimsPrincipal principal,
            CancellationToken cancellationToken)
        {
            LastPrincipal = principal;
            SupportedOperationKindsCalls++;
            return Task.FromResult(new McpSupportedOperationKindsOutput
            {
                SupportedKinds = ["AdminConfigChange", "Deploy", "Geoprocess", "MetadataRelease"]
            });
        }

        public Task<McpProposeOperationOutput> ProposeRollbackAsync(
            ClaimsPrincipal principal,
            McpProposeRollbackArgument argument,
            CancellationToken cancellationToken)
        {
            LastPrincipal = principal;
            RollbackArgument = argument;
            return Task.FromResult(new McpProposeOperationOutput
            {
                Outcome = "ProposalCreated",
                RequiresApproval = true,
                ProposalId = "proposal-1",
                ResourceUri = "honua://proposals/proposal-1",
            });
        }

        public Task<McpProposeOperationOutput> ProposeFindingAsync(ClaimsPrincipal principal, McpProposeFindingArgument argument, CancellationToken cancellationToken)
            => Proposal(principal);

        public Task<McpProposeOperationOutput> ProposeDeployPlanAsync(ClaimsPrincipal principal, McpDeployPlanArgument argument, CancellationToken cancellationToken)
            => Proposal(principal);

        public Task<McpProposeOperationOutput> ProposeDeployOperationAsync(ClaimsPrincipal principal, McpDeployMutationArgument argument, CancellationToken cancellationToken)
            => Proposal(principal);

        public McpPlatformReleaseConvergenceArgument? ConvergenceArgument { get; private set; }

        public Task<McpProposeOperationOutput> ProposePlatformReleaseConvergenceAsync(ClaimsPrincipal principal, McpPlatformReleaseConvergenceArgument argument, CancellationToken cancellationToken)
        {
            LastPrincipal = principal;
            ConvergenceArgument = argument;
            return Task.FromResult(new McpProposeOperationOutput
            {
                Outcome = ConvergenceOutcome,
                Code = "platform_release_version_mismatch",
                DeclaredVersion = "2026.1-rc.3",
                TargetVersion = argument.TargetVersion,
                ServingArtifactReference = "ghcr.io/honua/server@sha256:abc",
                IsCoVersioned = true,
            });
        }

        private Task<McpProposeOperationOutput> Proposal(ClaimsPrincipal principal)
        {
            LastPrincipal = principal;
            return Task.FromResult(new McpProposeOperationOutput { Outcome = "ProposalCreated", RequiresApproval = true, ProposalId = "proposal-1" });
        }

        public Task<McpProposeOperationOutput> ProposeMetadataReleaseAsync(ClaimsPrincipal principal, McpMetadataReleaseMutationArgument argument, CancellationToken cancellationToken)
            => Task.FromResult(new McpProposeOperationOutput());
    }
}
