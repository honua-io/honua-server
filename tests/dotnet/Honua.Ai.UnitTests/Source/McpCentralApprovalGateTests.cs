// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpCentralApprovalGateTests
{
    private static readonly string InlineGeoJsonArtifact =
        "data:application/geo+json;base64,"
        + Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"id":1}}]}"""));

    private static readonly string InlineGeoJsonArtifactSha256 =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(InlineGeoJsonArtifact)));

    private static readonly string ValidArtifactArguments =
        $$"""{"kind":"server-job-artifact","targetId":"target-1","jobId":"job-1","resultPackageId":"job-1:v1","artifactId":"job-1:artifact:1","referenceSha256":"{{InlineGeoJsonArtifactSha256}}","schema":"honua_data","table":"imported_out","intentId":"intent-1","targetSrid":4326}""";

    [UnitTest]
    public void EveryRegisteredTool_SideEffectClassMatchesReadOnlyAnnotation()
    {
        var tools = McpTaxonomyAlignmentTests.BuildAllRegisteredToolsForTest();
        tools.Should().NotBeEmpty();

        foreach (var tool in tools)
        {
            var isReadOnlyHint = tool.Describe().Annotations!.ReadOnlyHint == true;
            if (isReadOnlyHint)
            {
                tool.SideEffectClass.Should().Be(
                    McpToolSideEffectClass.ReadOnly,
                    $"read-only tool '{tool.Name}' must declare ReadOnly side-effect class");
            }
            else
            {
                tool.SideEffectClass.Should().NotBe(
                    McpToolSideEffectClass.ReadOnly,
                    $"write tool '{tool.Name}' must not declare ReadOnly side-effect class");
            }
        }
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_job_artifact")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestJobArtifact_AgentCallerWithAdminAuthority_FilesProposalWithoutImporting()
    {
        var harness = ImportArtifactHarness.Create();
        var context = harness.CreateApiKeyAgentContext();

        var response = await DispatchToolAsync(
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            context,
            ValidArtifactArguments);

        AssertProposal(response).GetProperty("proposalId").GetString().Should().Be(ProposalInvokerStub.ProposalId);
        await harness.Invoker.Received(1).SubmitAsync(
            Arg.Is<OperationRequest>(request => request.OperationId == McpApprovedToolCall.OperationId
                && request.Parameters[McpApprovedToolCall.ToolNameParameter] == IngestJobArtifactTool.ToolName
                && request.Parameters[McpApprovedToolCall.ArgumentsParameter]!.Contains("\"intentId\":\"intent-1\"")),
            Arg.Any<OperationPolicyContext>(),
            Arg.Any<CancellationToken>());
        await harness.ImportService.DidNotReceiveWithAnyArgs().ImportFileAsync(default!, default);
        await harness.JobService.Received().GetJobAsync("job-1", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_job_artifact")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestJobArtifact_AgentWhoCannotReadTheSourceJob_IsRefusedWithoutProposal()
    {
        var harness = ImportArtifactHarness.Create();
        harness.JobService.GetJobAsync("job-1", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new GeoprocessingAuthorizationException(requiresAuthentication: false));

        var response = await DispatchToolAsync(
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            harness.CreateMcpAgentContext(),
            ValidArtifactArguments);

        AssertToolError(response).GetProperty("code").GetString().Should().Be("permission_denied");
        await harness.Invoker.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_job_artifact")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestJobArtifact_AgentRoleOutsideMcpRoute_FilesProposalWithoutImporting()
    {
        var harness = ImportArtifactHarness.Create();
        var context = harness.CreateNonRouteApiKeyAgentContext();

        var response = await DispatchToolAsync(
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            context,
            ValidArtifactArguments);

        AssertProposal(response);
        await harness.ImportService.DidNotReceiveWithAnyArgs().ImportFileAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_job_artifact")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestJobArtifact_UnauthorizedCaller_ReturnsPermissionDeniedBeforeApprovalGate()
    {
        var harness = ImportArtifactHarness.CreateUnauthorized();
        var context = harness.CreateMcpAgentContext();

        var response = await DispatchToolAsync(
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            context,
            ValidArtifactArguments);

        var structured = AssertToolError(response);
        structured.GetProperty("code").GetString().Should().Be("permission_denied");
        await harness.ImportService.DidNotReceiveWithAnyArgs().ImportFileAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_job_artifact")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestJobArtifact_WithServerMintedApprovalEvidence_PassesCentralGate()
    {
        var harness = ImportArtifactHarness.Create();
        var context = harness.CreateApprovedMcpAgentContext();

        var response = await DispatchToolAsync(
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            context,
            """{"kind":"inline"}""");

        var structured = AssertToolError(response);
        structured.GetProperty("code").GetString().Should().Be("invalid_argument",
            "approved call must cross the central approval gate and reach tool validation");
    }

    [UnitTheory]
    [InlineData(HonuaEdition.Pro)]
    [InlineData(HonuaEdition.Enterprise)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_execute_plan")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ExecutePlan_AgentCaller_FilesProposalWithoutStartingJob(HonuaEdition edition)
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ProposeJobAsync(default!, default!, default)
            .ReturnsForAnyArgs(new GeoprocessingJobProposal("proposal-plan", ExecutePlanTool.AgentApprovalPolicyRef));
        var context = McpTestFactory.AuthenticatedHttpContext(edition: edition);
        context.Request.Path = "/mcp";
        var arguments = McpTestFactory.ToArguments(
            new McpExecutePlanArgument { Plan = McpTestFactory.CreateValidPlanInput() },
            McpJsonContext.Default.McpExecutePlanArgument);

        var response = await DispatchToolAsync(
            new ExecutePlanTool(jobService, NullLogger<ExecutePlanTool>.Instance),
            context,
            arguments.GetRawText());

        var proposal = AssertProposal(response);
        proposal.GetProperty("proposalId").GetString().Should().Be("proposal-plan");
        proposal.GetProperty("policyRef").GetString().Should().Be(ExecutePlanTool.AgentApprovalPolicyRef);
        await jobService.DidNotReceiveWithAnyArgs().SubmitJobAsync(default!, default, default!, default, default);
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /mcp tools/call honua_cancel_job")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task CancelJob_AgentCaller_FilesProposalWithoutCancelling()
    {
        var harness = ImportArtifactHarness.Create();
        harness.JobService.GetJobAsync("job-123", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobRecord
            {
                OperationId = "job-123",
                Status = ExecutionJobStatus.Running,
                CreatedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "buffer",
                },
            });
        var context = harness.CreateApiKeyAgentContext();

        var response = await DispatchToolAsync(
            new CancelJobTool(harness.JobService, NullLogger<CancelJobTool>.Instance),
            context,
            """{"jobId":"job-123"}""");

        AssertProposal(response);
        await harness.JobService.DidNotReceiveWithAnyArgs().CancelJobAsync(default!, default!, default);
        await harness.JobService.DidNotReceiveWithAnyArgs().CancelApprovedJobAsync(default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_job_artifact")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestJobArtifact_AgentSignedInWithBearerToken_IsRefusedWithoutProposal()
    {
        var harness = ImportArtifactHarness.Create();

        var response = await DispatchToolAsync(
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            harness.CreateBearerAgentContext(),
            ValidArtifactArguments);

        var refusal = AssertToolError(response);
        refusal.GetProperty("code").GetString().Should().Be("failed_precondition");
        refusal.GetProperty("message").GetString().Should().Contain("agent API key");
        await harness.Invoker.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default);
    }

    [UnitTest]
    public void EveryStateChangingTool_CanFileItsCallAsAProposal()
    {
        var tools = McpTaxonomyAlignmentTests.BuildAllRegisteredToolsForTest();

        tools.Where(tool => tool.SideEffectClass == McpToolSideEffectClass.MutatesState)
            .Should().OnlyContain(tool => tool is IMcpProposingTool,
                "an agent's call to a state-changing tool must become a proposal, never a refusal with no next step");
    }

    [UnitTest]
    public async Task AnyMutatingTool_WithoutPerToolApprovalCode_FailsClosedAtCentralDispatch()
    {
        var spyTool = new DirectMutatingSpyTool();
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.Request.Path = "/mcp";

        var response = await DispatchToolAsync(spyTool, context, "{}");

        var structured = AssertToolError(response);
        structured.GetProperty("code").GetString().Should().Be("failed_precondition");
        structured.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        structured.GetProperty("policyRef").GetString().Should().Be("operator.agent.mcp.honua_direct_mutator_spy");
        spyTool.InvocationCount.Should().Be(0, "central dispatch must block before InvokeAsync runs");
    }

    private static async Task<McpJsonRpcResponse?> DispatchToolAsync(
        IMcpTool tool,
        HttpContext context,
        string argumentsJson)
    {
        var surface = new McpDataAccessSurface(
            [tool],
            [],
            NullLogger<McpDataAccessSurface>.Instance);

        return await surface.DispatchAsync(
            context,
            new McpJsonRpcRequest
            {
                JsonRpc = "2.0",
                Id = McpTestFactory.ParseJson("\"gate-1\""),
                Method = "tools/call",
                Params = McpTestFactory.ParseJson($$"""{"name":"{{tool.Name}}","arguments":{{argumentsJson}}}"""),
            },
            CancellationToken.None);
    }

    private static JsonElement AssertProposal(McpJsonRpcResponse? response)
    {
        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        (result.TryGetProperty("isError", out var isError) && isError.GetBoolean()).Should().BeFalse(result.GetRawText());
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("AwaitingApproval", result.GetRawText());
        structured.GetProperty("requiresApproval").GetBoolean().Should().BeTrue();
        return structured;
    }

    private static JsonElement AssertToolError(McpJsonRpcResponse? response)
    {
        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        return result.GetProperty("structuredContent");
    }

    private sealed class ImportArtifactHarness
    {
        private readonly ServiceProvider _services;

        private ImportArtifactHarness(ServiceProvider services) => _services = services;

        public IFileImportService ImportService => _services.GetRequiredService<IFileImportService>();

        public IGeoprocessingJobService JobService => _services.GetRequiredService<IGeoprocessingJobService>();

        public IOperationInvoker Invoker => _services.GetRequiredService<IOperationInvoker>();

        public static ImportArtifactHarness Create() => Build(AuthorizationResult.Success());

        public static ImportArtifactHarness CreateUnauthorized() => Build(AuthorizationResult.Failed());

        public DefaultHttpContext CreateMcpAgentContext()
        {
            var context = CreateBaseContext();
            context.Request.Path = "/mcp";
            return context;
        }

        public DefaultHttpContext CreateNonRouteAgentContext()
        {
            var context = CreateBaseContext();
            ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim(ClaimTypes.Role, AgentApprovalRule.AgentRole));
            return context;
        }

        public DefaultHttpContext CreateApiKeyAgentContext()
        {
            var context = CreateMcpAgentContext();
            context.User = ApiKeyAgent();
            return context;
        }

        public DefaultHttpContext CreateNonRouteApiKeyAgentContext()
        {
            var context = CreateBaseContext();
            context.User = ApiKeyAgent();
            ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim(ClaimTypes.Role, AgentApprovalRule.AgentRole));
            return context;
        }

        public DefaultHttpContext CreateBearerAgentContext()
        {
            var context = CreateMcpAgentContext();
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "agent-subject"), new Claim("iss", "https://idp.example")],
                "Bearer"));
            return context;
        }

        private static ClaimsPrincipal ApiKeyAgent() => new(new ClaimsIdentity(
            [
                new Claim("api_key_id", "6f1c1a52-58e4-4a5e-9d8c-2d0b4f3c7a11"),
                new Claim(ClaimTypes.Name, "agent-key"),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            AuthenticationExtensions.ApiKeyScheme));

        public DefaultHttpContext CreateApprovedMcpAgentContext()
        {
            var context = CreateMcpAgentContext();
            var identity = (ClaimsIdentity)context.User.Identity!;
            identity.AddClaim(new Claim(ClaimTypes.Role, AdminApiKeyPermission.ApprovedOperationRole));
            identity.AddClaim(CanonicalSecurityActor.CreateStampedClaim(
                AdminApiKeyPermission.PermissionClaimType,
                AdminApiKeyPermission.CreateApprovedOperationGrant("POST", "/api/v1/admin/import/upload")));
            return context;
        }

        private DefaultHttpContext CreateBaseContext()
        {
            var context = McpTestFactory.AuthenticatedHttpContext();
            context.RequestServices = _services;
            return context;
        }

        private static ImportArtifactHarness Build(AuthorizationResult authorizationResult)
        {
            var services = new ServiceCollection();
            var importService = Substitute.For<IFileImportService>();
            importService.Limits.Returns(new ImportLimits());
            services.AddSingleton(importService);

            var jobService = Substitute.For<IGeoprocessingJobService>();
            jobService.GetJobAsync("job-1", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
                .Returns(new ExecutionJobRecord
                {
                    OperationId = "job-1",
                    Version = 1,
                    Status = ExecutionJobStatus.Succeeded,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    ArtifactReferences = [InlineGeoJsonArtifact],
                    Spec = new ExecutionJobSpec
                    {
                        TargetKind = BatchComputeTargetKind.LocalProcess,
                        Backend = "local",
                        Kind = ExecutionJobKind.Geoprocessing,
                        WorkloadName = "test",
                    },
                });
            services.AddSingleton(jobService);
            services.AddSingleton(Substitute.For<IServerJobArtifactImportLedger>());

            var authorization = Substitute.For<IAuthorizationService>();
            authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
                .Returns(authorizationResult);
            services.AddSingleton(authorization);
            services.AddSingleton(CreateTenantContext());
            services.AddSingleton(ProposalInvokerStub.Create());
            return new ImportArtifactHarness(services.BuildServiceProvider());
        }

        private static ITenantContext CreateTenantContext()
        {
            var tenant = Substitute.For<ITenantContext>();
            tenant.TenantId.Returns("default");
            tenant.RequireTenantId(out Arg.Any<string>(), out Arg.Any<string?>())
                .Returns(call =>
                {
                    call[0] = "default";
                    call[1] = null;
                    return true;
                });
            return tenant;
        }
    }

    private sealed class DirectMutatingSpyTool : IMcpTool
    {
        public int InvocationCount { get; private set; }

        public string Name => "honua_direct_mutator_spy";

        public string WorkflowFamily => McpTelemetry.WorkflowFamily.Execution;

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

        public McpToolDescriptor Describe() => new()
        {
            Name = Name,
            Title = "Direct mutator spy",
            Description = "Test mutating tool without per-tool approval checks.",
            InputSchema = McpTestFactory.ParseJson("""{"type":"object","additionalProperties":false,"properties":{}}"""),
            Annotations = McpToolAnnotationSets.Write("Direct mutator spy", destructive: false, idempotent: false),
        };

        public Task<McpToolsCallResult> InvokeAsync(
            HttpContext httpContext,
            JsonElement? arguments,
            CancellationToken cancellationToken)
        {
            InvocationCount++;
            return Task.FromResult(McpToolHelpers.SuccessJsonElement(McpTestFactory.ParseJson("""{"mutated":true}""")));
        }
    }
}
