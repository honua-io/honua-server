// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed partial class PublishedOperationToolTests
{
    private const string DeterministicReadOnlyOpId = "geo.summary";
    private const string MutatingOpId = "geo.export";

    // ---- Descriptor projection -------------------------------------------------

    [UnitTest]
    public void Describe_ReadOnlyDeterministicDescriptor_ProjectsTypedToolWithSchemaAndAnnotations()
    {
        var tool = new PublishedOperationTool(
            DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        var descriptor = tool.Describe();

        descriptor.Name.Should().Be("honua_op_geo_summary");
        descriptor.Title.Should().NotBeNullOrWhiteSpace();
        descriptor.Description.Should().Contain("policy decision point");
        descriptor.Description.Should().Contain("deterministic");

        // Typed input schema projected from the descriptor's parameters.
        descriptor.InputSchema.GetProperty("type").GetString().Should().Be("object");
        descriptor.InputSchema.GetProperty("properties").TryGetProperty("layerId", out _).Should().BeTrue();
        descriptor.InputSchema.GetProperty("required").EnumerateArray()
            .Select(e => e.GetString()).Should().Contain("layerId");

        // Output schema + read-only annotation for a read-only descriptor.
        descriptor.OutputSchema.Should().NotBeNull();
        descriptor.OutputSchema!.Value.GetProperty("properties").TryGetProperty("deterministic", out _)
            .Should().BeTrue();
        descriptor.Annotations!.ReadOnlyHint.Should().BeTrue();
    }

    [UnitTest]
    public void Describe_MutatingDescriptor_ProjectsWriteAnnotations()
    {
        var tool = new PublishedOperationTool(MutatingDescriptor(), "cat-v1", NullLogger.Instance);

        var descriptor = tool.Describe();

        descriptor.Name.Should().Be("honua_op_geo_export");
        descriptor.Annotations!.ReadOnlyHint.Should().BeFalse("a data-mutating operation is not read-only");
    }

    [UnitTest]
    public void PublishedOperationSchemas_AdvertiseCanonicalEnvelope()
    {
        var schemas = new[]
        {
            McpToolOutputSchemas.PublishServiceOutputSchema,
            McpToolOutputSchemas.PublishResultOutputSchema,
            McpToolOutputSchemas.OperationToolOutputSchema
        };
        var envelopeFields = new[]
        {
            "operationId",
            "operationInstanceId",
            "handleId",
            "proposalId",
            "correlationId",
            "auditId",
            "createdAt",
            "updatedAt",
            "authorizationOutcome",
            "policyOutcome",
            "resourceIds",
            "evidenceRefs"
        };

        // codeql[cs/linq/missed-select]: asserts every schema carries the canonical envelope fields
        foreach (var schema in schemas)
        {
            var properties = schema.GetProperty("properties");
            foreach (var field in envelopeFields)
            {
                properties.TryGetProperty(field, out _).Should().BeTrue($"{field} is part of the canonical operation envelope");
            }
        }
    }

    [UnitTest]
    public void PublishResultOutputSchema_AllowsBothHandleAndProposalId()
    {
        // McpToolDescriptor.OutputSchema widens the raw oneOf via IncludeErrorEnvelope into
        // successBranch.anyOf, so the advertised schema accepts responses with both fields.
        var descriptor = new McpToolDescriptor
        {
            Name = PublishResultTool.ToolName,
            Description = "test",
            InputSchema = McpToolOutputSchemas.PublishResultOutputSchema,
            OutputSchema = McpToolOutputSchemas.PublishResultOutputSchema,
        };
        var schema = descriptor.OutputSchema!.Value;
        var successBranch = schema.GetProperty("oneOf")[0];
        successBranch.TryGetProperty("anyOf", out var branches).Should().BeTrue();
        branches.GetArrayLength().Should().Be(2);
    }

    [UnitTest]
    public void ProjectName_SanitizesOperationIdIntoToolName()
    {
        PublishedOperationTool.ProjectName("service.publish").Should().Be("honua_op_service_publish");
        PublishedOperationTool.ProjectName("Geo.Buffer-2").Should().Be("honua_op_geo_buffer_2");
        PublishedOperationTool.ProjectName("admin.server.status").Should().Be("honua_admin_server_status");
    }

    [UnitTest]
    public void AdminServerStatus_UsesResultsFamilyAndLiveMetadata()
    {
        var tool = new PublishedOperationTool(
            AdminServerStatusDescriptor(), "cat-v1", NullLogger.Instance);

        tool.WorkflowFamily.Should().Be(McpTelemetry.WorkflowFamily.Results);
        tool.IsDeterministic.Should().BeFalse();

        var descriptor = tool.Describe();
        descriptor.Description.Should().Contain("live runtime status");
        descriptor.Description.Should().NotContain("param-keyed-cached");
        descriptor.Description.Should().NotContain("AI-assisted");
    }

    [UnitTest]
    public async Task Source_Enabled_PublishesAdminDescriptorWithAdminToolName()
    {
        var source = new PublishedOperationToolSource(
            Catalog(AdminServerStatusDescriptor()),
            Options.Create(new McpPublishedOperationOptions { Enabled = true }),
            NullLogger<PublishedOperationToolSource>.Instance);

        var tools = await source.GetToolsAsync(CancellationToken.None);

        tools.Should().ContainSingle().Which.Name.Should().Be("honua_admin_server_status");
    }

    [UnitTest]
    [Endpoint("POST /mcp tools/call honua_admin_server_status")]
    public async Task Invoke_AdminOperation_RequiresSharedAdminPolicyBeforeExecution()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle("admin.server.status"));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Failed());
        var tool = new PublishedOperationTool(
            AdminServerStatusDescriptor(), "cat-v1", NullLogger.Instance);

        var invocation = () => tool.InvokeAsync(
            Context(invoker, authorization: authorization, roles: ["viewer"]),
            arguments: null,
            CancellationToken.None);

        await invocation.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        invoker.SubmitCount.Should().Be(0, "admin authorization must run before the operation dispatcher");
        await authorization.Received(1).AuthorizeAsync(
            Arg.Any<ClaimsPrincipal>(),
            Arg.Is<object>(resource => ((HttpContext)resource).Request.Method == HttpMethods.Get),
            AuthenticationExtensions.AdminPolicy);
    }

    [UnitTest]
    [Endpoint("POST /mcp tools/call honua_admin_server_status")]
    public async Task Invoke_AdminOperation_WithAdminPolicyGrant_ExecutesLiveOperation()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle("admin.server.status"));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Success());
        var tool = new PublishedOperationTool(
            AdminServerStatusDescriptor(), "cat-v1", NullLogger.Instance);

        var result = await tool.InvokeAsync(
            Context(invoker, authorization: authorization, roles: ["admin"]),
            arguments: null,
            CancellationToken.None);

        result.StructuredContent.Should().NotBeNull();
        var structuredContent = result.StructuredContent!.Value;
        structuredContent.GetProperty("status").GetString().Should().Be("Completed");
        structuredContent.GetProperty("deterministic").GetBoolean().Should().BeFalse();
        invoker.SubmitCount.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("password")]
    [InlineData("Password")]
    [InlineData("apiKey")]
    [InlineData("token")]
    public async Task Invoke_ConnectionCreateWithInlineSecret_RejectsBeforeDispatch(string field)
    {
        var descriptor = AdminConnectImportOperationCatalog.Descriptors.Single(
            operation => operation.OperationId == "admin.connections.create");
        var tool = new PublishedOperationTool(descriptor, "cat-v1", NullLogger.Instance);
        tool.Describe().InputSchema.GetProperty("properties").TryGetProperty(field, out _).Should().BeFalse();
        var invoker = new CountingInvoker(_ => CompletedHandle(descriptor.OperationId));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object>(), AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Success());
        var arguments = Args(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["name"] = "inline-secret-must-not-dispatch",
            ["secretReference"] = "env:HONUA_TEST_CONNECTION",
            ["secretType"] = "env",
            [field] = "sensitive-value-must-not-be-echoed",
        }));

        var invoke = () => tool.InvokeAsync(
            Context(invoker, authorization: authorization, roles: ["admin"]), arguments, CancellationToken.None);

        var error = await invoke.Should().ThrowAsync<GeoprocessingValidationException>();
        error.Which.Message.Should().NotContain("sensitive-value-must-not-be-echoed");
        invoker.SubmitCount.Should().Be(0, "unadvertised inline credentials must never enter the operation runtime");
    }

    [UnitTest]
    public async Task Invoke_ConnectionCreateWithSecretReference_FilesAProposalThatKeepsTheReference()
    {
        var descriptor = AdminConnectImportOperationCatalog.Descriptors.Single(
            operation => operation.OperationId == "admin.connections.create");
        var executor = new RecordingExecutor(descriptor.OperationId);
        var bridge = new CapturingProposalBridge();
        using var catalog = new OperationCatalog([new AdminConnectImportOperationDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog, [executor],
            new AllowAllPolicyDecisionPoint(), TimeProvider.System, bridge);
        var tool = new PublishedOperationTool(descriptor, "cat-v1", NullLogger.Instance);

        var result = await tool.InvokeAsync(
            Context(dispatcher, authorization: ProposalAuthorization(), roles: ["admin"]),
            Args("""{"name":"reference-only","secretReference":"env:HONUA_TEST_CONNECTION","secretType":"env"}"""),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.StructuredContent!.Value.GetProperty("status").GetString().Should().Be("RequiresApproval");
        executor.SubmitCount.Should().Be(0);
        bridge.Calls.Should().Be(1);
        bridge.Request!.Parameters["secretReference"].Should().Be("env:HONUA_TEST_CONNECTION");
        bridge.Request.Parameters["secretType"].Should().Be("env");
        bridge.Request.Parameters.Should().NotContainKey("password");
    }

    // ---- Governance through the policy decision point --------------------------

    [UnitTest]
    [Endpoint("POST /mcp tools/call honua_op_geo_export")]
    public async Task Invoke_OperatorGate_FailsClosedWithoutExecuting()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(MutatingOpId));
        var tool = new PublishedOperationTool(MutatingDescriptor(), "cat-v1", NullLogger.Instance);

        var result = await tool.InvokeAsync(
            Context(
                invoker,
                gateApproval: ApprovalRequirement.Required(
                    "operator.publish",
                    "publish-requires-approval")),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);

        var body = result.StructuredContent!.Value;
        result.IsError.Should().BeTrue();
        body.GetProperty("status").GetString().Should().Be("error");
        body.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        body.GetProperty("policyRef").GetString().Should().Be($"operations/{MutatingOpId}");
        invoker.SubmitCount.Should().Be(0, "operator-gated MCP operations must fail closed before dispatch");
    }

    [UnitTest]
    [Endpoint("POST /mcp tools/call honua_op_geo_export")]
    public async Task Invoke_PolicyDenies_ReturnsDeniedWithoutExecuting()
    {
        var executor = new RecordingExecutor(MutatingOpId);
        var invoker = Dispatcher(
            MutatingDescriptor(),
            executor,
            new OperationPolicyOptions
            {
                Enabled = true,
                DefaultDecision = PolicyDecisionKind.Deny,
                DefaultReason = "Denied by policy on this tier.",
            });

        var tool = new PublishedOperationTool(ApprovalFreeMutatingDescriptor(), "cat-v1", NullLogger.Instance);
        var result = await tool.InvokeAsync(Context(invoker), Args("""{"layerId":"7"}"""), CancellationToken.None);

        var body = result.StructuredContent!.Value;
        body.GetProperty("status").GetString().Should().Be("Denied");
        body.GetProperty("requiresApproval").GetBoolean().Should().BeFalse();
        executor.SubmitCount.Should().Be(0, "a denied operation must never reach the executor");
    }

    [UnitTest]
    [Endpoint("POST /mcp tools/call honua_op_geo_export")]
    public async Task Invoke_ApprovalGatedInstallation_FailsClosedBeforeInvoker()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(MutatingOpId));

        var tool = new PublishedOperationTool(MutatingDescriptor(), "cat-v1", NullLogger.Instance);
        var result = await tool.InvokeAsync(Context(invoker), Args("""{"layerId":"7"}"""), CancellationToken.None);

        var body = result.StructuredContent!.Value;
        result.IsError.Should().BeTrue();
        body.GetProperty("code").GetString().Should().Be(McpErrorMapper.Codes.FailedPrecondition);
        body.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        body.GetProperty("policyRef").GetString().Should().Be("operations/geo.export");
        invoker.SubmitCount.Should().Be(0, "approval-gated MCP calls must not reach IOperationInvoker");
    }

    [UnitTest]
    [Endpoint("POST /mcp tools/call honua_op_geo_export")]
    public async Task Invoke_ApprovalFreeInstallation_Executes()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(DeterministicReadOnlyOpId));
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        var result = await tool.InvokeAsync(Context(invoker), Args("""{"layerId":"7"}"""), CancellationToken.None);

        var body = result.StructuredContent!.Value;
        result.IsError.Should().BeFalse();
        body.GetProperty("status").GetString().Should().Be("Completed");
        invoker.SubmitCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Invoke_PopulatesTierAndRolesOnPolicyContext()
    {
        OperationPolicyContext? captured = null;
        var invoker = new CapturingInvoker((_, ctx) =>
        {
            captured = ctx;
            return CompletedHandle(MutatingOpId);
        });

        var tool = new PublishedOperationTool(ApprovalFreeMutatingDescriptor(), "cat-v1", NullLogger.Instance);
        var context = Context(invoker, license: ProEdition(), roles: ["operator", "publisher"]);

        await tool.InvokeAsync(context, Args("""{"layerId":"7"}"""), CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Tier.Should().Be("pro", "tier is resolved from the running edition for tier-aware policy");
        captured.Roles.Should().BeEquivalentTo("operator", "publisher");
        captured.PrincipalId.Should().Be("test:subject:-:subject-agent-x");
    }

    // ---- Deterministic, param-keyed caching ------------------------------------

    [UnitTest]
    public async Task Invoke_DeterministicReadOnly_CachesOnParams()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(DeterministicReadOnlyOpId) with
        {
            AuditId = "audit-original",
        });
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        var first = await tool.InvokeAsync(
            Context(invoker, cache), Args("""{"layerId":"7"}"""), CancellationToken.None);
        var second = await tool.InvokeAsync(
            Context(invoker, cache), Args("""{"layerId":"7"}"""), CancellationToken.None);

        invoker.SubmitCount.Should().Be(1, "identical inputs must be served from the param-keyed cache");
        var firstBody = first.StructuredContent!.Value;
        var secondBody = second.StructuredContent!.Value;
        firstBody.GetProperty("cacheHit").GetBoolean().Should().BeFalse();
        secondBody.GetProperty("cacheHit").GetBoolean().Should().BeTrue();
        secondBody.GetProperty("deterministic").GetBoolean().Should().BeTrue();
        secondBody.GetProperty("operationInstanceId").GetString().Should()
            .NotBe(firstBody.GetProperty("operationInstanceId").GetString());
        secondBody.GetProperty("handleId").GetString().Should()
            .Be(secondBody.GetProperty("operationInstanceId").GetString());
        secondBody.GetProperty("correlationId").GetString().Should()
            .NotBe(firstBody.GetProperty("correlationId").GetString());
        secondBody.GetProperty("createdAt").GetDateTimeOffset().Should()
            .BeOnOrAfter(firstBody.GetProperty("createdAt").GetDateTimeOffset());
        secondBody.GetProperty("auditId").GetString().Should().StartWith("audit-dev-");
        secondBody.GetProperty("auditId").GetString().Should().NotBe("audit-original",
            "the cached payload audit identity is evidence, not the new invocation audit identity");
        secondBody.GetProperty("evidenceRefs").EnumerateArray().Select(item => item.GetString()).Should()
            .Contain("cached-operation-instance:op-done")
            .And.Contain("cached-audit:audit-original");

        // A different parameter is a cache miss → re-executes.
        await tool.InvokeAsync(Context(invoker, cache), Args("""{"layerId":"9"}"""), CancellationToken.None);
        invoker.SubmitCount.Should().Be(2, "a different parameter set is a distinct cache key");
    }

    [UnitTest]
    public async Task Invoke_SameParams_DifferentPrincipal_MissesCacheAndTakesFreshPolicyRoundTrip()
    {
        // Security regression: the cache key includes the full
        // policy-relevant principal context, and a cache hit skips the policy
        // decision point — so a result cached under a policy-ALLOWED privileged
        // caller must NEVER be served to a different caller with the same params.
        // Policy here: role "admin" → Allow, everyone else → Deny. Caller A (admin)
        // executes and is cached; caller B (no roles), same params, must MISS the
        // cache, take a fresh policy round-trip, and be DENIED — not receive A's
        // cached result.
        var executor = new RecordingExecutor(DeterministicReadOnlyOpId);
        var invoker = Dispatcher(
            DeterministicReadOnlyDescriptor(),
            executor,
            new OperationPolicyOptions
            {
                Enabled = true,
                DefaultDecision = PolicyDecisionKind.Deny,
                DefaultReason = "Denied for non-admin callers.",
                Rules =
                {
                    new OperationPolicyRule { OperationId = "*", Role = "admin", Decision = PolicyDecisionKind.Allow },
                },
            });
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        // Privileged caller A: allowed, executed, cached.
        var first = await tool.InvokeAsync(
            Context(invoker, cache, roles: ["admin"], principalName: "agent-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        first.StructuredContent!.Value.GetProperty("status").GetString().Should().Be("Completed");
        executor.SubmitCount.Should().Be(1);

        // Low-privilege caller B, identical params: fresh policy round-trip → Denied.
        var second = await tool.InvokeAsync(
            Context(invoker, cache, roles: null, principalName: "agent-b"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);

        var body = second.StructuredContent!.Value;
        body.GetProperty("status").GetString().Should().Be("Denied",
            "the policy decision point must be consulted for B instead of serving A's cached allow");
        body.GetProperty("cacheHit").GetBoolean().Should().BeFalse();
        executor.SubmitCount.Should().Be(1, "the denied caller never reaches the executor");

        // And A's own cache entry is unaffected: A re-invoking with the same params
        // is a hit with no re-execution.
        var third = await tool.InvokeAsync(
            Context(invoker, cache, roles: ["admin"], principalName: "agent-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        third.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeTrue();
        executor.SubmitCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Invoke_SameParams_SamePrincipalDifferentRoles_MissesCache()
    {
        // Roles are part of the cache key: the same principal whose role set changed
        // (e.g. a revoked grant) must not ride a result cached under the old roles.
        var invoker = new CountingInvoker(_ => CompletedHandle(DeterministicReadOnlyOpId));
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        await tool.InvokeAsync(
            Context(invoker, cache, roles: ["admin"]), Args("""{"layerId":"7"}"""), CancellationToken.None);
        await tool.InvokeAsync(
            Context(invoker, cache, roles: ["viewer"]), Args("""{"layerId":"7"}"""), CancellationToken.None);

        invoker.SubmitCount.Should().Be(2, "a changed role set is a distinct principal context and misses the cache");
    }

    [UnitTest]
    public async Task Invoke_SameParamsSamePrincipalDifferentTenant_MissesCache()
    {
        // Security regression: the deterministic result cache is a process-wide
        // singleton and OperationPolicyContext.PrincipalId is the canonical actor id,
        // which is deliberately NOT tenant-qualified. Before the tenant component was
        // added to the cache key, one caller with an identical actor/tier/role set and
        // identical parameters moving between two tenants was served the FIRST tenant's
        // cached result — a cross-tenant read that never reaches the policy decision
        // point. Each tenant must take its own round-trip.
        var invoker = new CountingInvoker(_ => CompletedHandle(DeterministicReadOnlyOpId));
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        var first = await tool.InvokeAsync(
            Context(invoker, cache, principalName: "agent-a", tenantId: "tenant-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        var second = await tool.InvokeAsync(
            Context(invoker, cache, principalName: "agent-a", tenantId: "tenant-b"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);

        invoker.SubmitCount.Should().Be(
            2, "the same actor in a different tenant is a distinct cache key and must re-execute");
        second.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeFalse(
            "serving tenant-a's cached result to tenant-b would be a cross-tenant read");
        first.StructuredContent!.Value.GetProperty("cacheKey").GetString().Should()
            .NotBe(second.StructuredContent!.Value.GetProperty("cacheKey").GetString());

        // The first tenant's own entry still hits: tenant scoping isolates, it does not
        // disable caching.
        var third = await tool.InvokeAsync(
            Context(invoker, cache, principalName: "agent-a", tenantId: "tenant-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        third.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeTrue();
        invoker.SubmitCount.Should().Be(2);
    }

    [UnitTest]
    public async Task Invoke_NarrowedScope_DoesNotReceiveCachedAllow()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle("folder.list"));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Success());
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(
            DeterministicReadOnlyDescriptor() with { OperationId = "folder.list" },
            "cat-v1",
            NullLogger.Instance);

        var first = await tool.InvokeAsync(
            Context(invoker, cache, authorization: authorization, roles: ["admin"], scopes: [OperatorScopeCatalog.Read], principalName: "agent-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        first.StructuredContent!.Value.GetProperty("status").GetString().Should().Be("Completed");
        first.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeFalse();
        invoker.SubmitCount.Should().Be(1);

        var second = await tool.InvokeAsync(
            Context(invoker, cache, authorization: authorization, roles: ["admin"], scopes: [OperatorScopeCatalog.Discover], principalName: "agent-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        var body = second.StructuredContent!.Value;
        body.GetProperty("status").GetString().Should().Be("Denied");
        body.GetProperty("cacheHit").GetBoolean().Should().BeFalse();
        invoker.SubmitCount.Should().Be(1, "a narrowed token must not be served the cached allow");

        var third = await tool.InvokeAsync(
            Context(invoker, cache, authorization: authorization, roles: ["admin"], scopes: [OperatorScopeCatalog.Read], principalName: "agent-a"),
            Args("""{"layerId":"7"}"""),
            CancellationToken.None);
        third.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeTrue();
        invoker.SubmitCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Invoke_DifferentConnection_MissesCache()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(DeterministicReadOnlyOpId));
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        await tool.InvokeAsync(
            Context(invoker, cache),
            Args("""{"layerId":"7","connectionId":"conn-a"}"""),
            CancellationToken.None);
        var second = await tool.InvokeAsync(
            Context(invoker, cache),
            Args("""{"layerId":"7","connectionId":"conn-b","serviceName":"roads"}"""),
            CancellationToken.None);

        invoker.SubmitCount.Should().Be(2, "connection and service are part of the cache key");
        second.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    public void BuildKey_DelimiterBearingComponents_AreCollisionFree()
    {
        // The pre-image is assembled from caller-influenced values (tenant, schema,
        // roles, parameter names/values). Without per-component escaping, a value
        // carrying the component delimiter could be re-parsed into another caller's
        // key — the same injectivity requirement as the MCP session
        // binding key.
        var left = IPublishedOperationCache.BuildKey(
            "op",
            "cat-v1",
            new Dictionary<string, string?>(StringComparer.Ordinal),
            new OperationPolicyContext { PrincipalId = "actor", TenantId = "a|b", SchemaName = "s" });
        var right = IPublishedOperationCache.BuildKey(
            "op",
            "cat-v1",
            new Dictionary<string, string?>(StringComparer.Ordinal),
            new OperationPolicyContext { PrincipalId = "actor", TenantId = "a", SchemaName = "b|s" });

        left.Should().NotBe(right);

        // An absent tenant is distinct from a tenant literally named like the reserved
        // absent tag, so "no tenant" can never collide with a concrete tenant.
        var absentTenant = IPublishedOperationCache.BuildKey(
            "op",
            "cat-v1",
            new Dictionary<string, string?>(StringComparer.Ordinal),
            new OperationPolicyContext { PrincipalId = "actor", TenantId = null });
        var literalTenant = IPublishedOperationCache.BuildKey(
            "op",
            "cat-v1",
            new Dictionary<string, string?>(StringComparer.Ordinal),
            new OperationPolicyContext { PrincipalId = "actor", TenantId = "none" });

        absentTenant.Should().NotBe(literalTenant);

        // The key is returned to the caller, so it must not carry the routed schema or
        // the role set in plaintext.
        var disclosing = IPublishedOperationCache.BuildKey(
            "op",
            "cat-v1",
            new Dictionary<string, string?>(StringComparer.Ordinal),
            new OperationPolicyContext
            {
                PrincipalId = "actor",
                TenantId = "tenant-secret",
                SchemaName = "schema-secret",
                Roles = ["role-secret"],
            });

        disclosing.Should().StartWith("sha256:");
        disclosing.Should().NotContain("schema-secret").And.NotContain("role-secret");
    }

    [UnitTest]
    public void BuildKey_NullEmptyAndWhitespaceParameters_AreDistinct()
    {
        var context = new OperationPolicyContext { PrincipalId = "actor" };
        var keys = new string?[] { null, string.Empty, " " }
            .Select(value => IPublishedOperationCache.BuildKey(
                "op",
                "cat-v1",
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["value"] = value },
                context));

        keys.Should().OnlyHaveUniqueItems(
            "null, empty, and whitespace parameter values are distinct executor inputs");
    }

    [UnitTest]
    public async Task Invoke_MutatingOperation_IsNeverCached()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(MutatingOpId));
        var cache = new PublishedOperationCache();
        var tool = new PublishedOperationTool(ApprovalFreeMutatingDescriptor(), "cat-v1", NullLogger.Instance);

        await tool.InvokeAsync(Context(invoker, cache), Args("""{"layerId":"7"}"""), CancellationToken.None);
        var second = await tool.InvokeAsync(
            Context(invoker, cache), Args("""{"layerId":"7"}"""), CancellationToken.None);

        invoker.SubmitCount.Should().Be(2, "a side-effecting operation must re-execute every time");
        second.StructuredContent!.Value.GetProperty("cacheHit").GetBoolean().Should().BeFalse();
        second.StructuredContent!.Value.TryGetProperty("cacheKey", out _)
            .Should().BeFalse("a non-cacheable operation carries no cache key");
    }

    [UnitTest]
    public async Task Invoke_WhenInvokerUnavailable_ReturnsProtocolErrorWithoutSyntheticEnvelope()
    {
        var tool = new PublishedOperationTool(DeterministicReadOnlyDescriptor(), "cat-v1", NullLogger.Instance);

        var result = await tool.InvokeAsync(
            Context(invoker: null), Args("""{"layerId":"7"}"""), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.StructuredContent!.Value.GetProperty("status").GetString().Should().Be("error");
        result.StructuredContent!.Value.TryGetProperty("operationInstanceId", out _).Should().BeFalse();
        result.StructuredContent!.Value.GetProperty("message").GetString()
            .Should().Be("An internal MCP operation failed.");
    }

    // ---- Tool source: publish / deterministic mode -----------------------------

    [UnitTest]
    public async Task Source_Disabled_PublishesNothing()
    {
        var source = new PublishedOperationToolSource(
            Catalog(DeterministicReadOnlyDescriptor(), MutatingDescriptor()),
            Options.Create(new McpPublishedOperationOptions { Enabled = false }),
            NullLogger<PublishedOperationToolSource>.Instance);

        (await source.GetToolsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [UnitTest]
    public async Task Source_Enabled_PublishesDescriptorsAndExcludesHandAuthoredOps()
    {
        var source = new PublishedOperationToolSource(
            Catalog(DeterministicReadOnlyDescriptor(), MutatingDescriptor(), ServicePublishDescriptor(), StylePresetOperation.BuildDescriptor()),
            Options.Create(new McpPublishedOperationOptions { Enabled = true }),
            NullLogger<PublishedOperationToolSource>.Instance,
            requestMappers: [new TestApprovalMapper(MutatingOpId), new StylePresetApprovalMapper()]);

        var names = (await source.GetToolsAsync(CancellationToken.None)).Select(t => t.Name).ToArray();

        names.Should().Contain(["honua_op_geo_summary", "honua_op_geo_export"]);
        names.Should().NotContain("honua_op_service_publish",
            "service.publish is already exposed by honua_publish_service");
        names.Should().NotContain("honua_op_style_apply_preset",
            "style.apply-preset is already exposed by honua_apply_style_preset");
    }

    [UnitTest]
    public async Task Source_DeterministicMode_PublishesOnlyDeterministicDescriptors()
    {
        var source = new PublishedOperationToolSource(
            Catalog(DeterministicReadOnlyDescriptor(), MutatingDescriptor()),
            Options.Create(new McpPublishedOperationOptions { Enabled = true, DeterministicOnly = true }),
            NullLogger<PublishedOperationToolSource>.Instance,
            requestMappers: [new TestApprovalMapper(MutatingOpId)]);

        var names = (await source.GetToolsAsync(CancellationToken.None)).Select(t => t.Name).ToArray();

        names.Should().Contain("honua_op_geo_summary");
        names.Should().NotContain("honua_op_geo_export",
            "the mutating operation is AI-assisted and excluded from deterministic mode");
    }

    [UnitTest]
    public async Task Source_RepeatedCalls_ReuseProjectionUntilCatalogVersionChanges()
    {
        // the projection is rebuilt only when the catalog version changes, so
        // repeated tools/list calls do not resolve executors or rebuild tool schemas.
        var executorResolutions = 0;
        var scopeFactory = new ServiceCollection()
            .AddScoped<IOperationExecutor>(_ =>
            {
                executorResolutions++;
                return new RecordingExecutor(DeterministicReadOnlyOpId);
            })
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var catalog = Catalog(DeterministicReadOnlyDescriptor());
        var source = new PublishedOperationToolSource(
            catalog,
            Options.Create(new McpPublishedOperationOptions { Enabled = true }),
            NullLogger<PublishedOperationToolSource>.Instance,
            scopeFactory);

        var first = await source.GetToolsAsync(CancellationToken.None);
        var second = await source.GetToolsAsync(CancellationToken.None);

        second.Should().BeSameAs(first);
        executorResolutions.Should().Be(1);

        catalog.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(new OperationCatalogSnapshot
        {
            CatalogVersion = "cat-v2",
            GeneratedAt = DateTimeOffset.UnixEpoch,
            ProviderIds = ["test"],
            Operations = [DeterministicReadOnlyDescriptor()],
        });

        var third = await source.GetToolsAsync(CancellationToken.None);

        third.Should().NotBeSameAs(first);
        third.Select(t => t.Name).Should().Equal(first.Select(t => t.Name));
        executorResolutions.Should().Be(2);

        // The version hashes ids only, so a replaced descriptor under the same
        // version still rebuilds the projection.
        catalog.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(new OperationCatalogSnapshot
        {
            CatalogVersion = "cat-v2",
            GeneratedAt = DateTimeOffset.UnixEpoch,
            ProviderIds = ["test"],
            Operations = [DeterministicReadOnlyDescriptor()],
        });

        var fourth = await source.GetToolsAsync(CancellationToken.None);

        fourth.Should().NotBeSameAs(third);
        executorResolutions.Should().Be(3);
    }

    // ---- Surface merge: published tools appear in tools/list and are callable ---

    [UnitTest]
    [Endpoint("POST /mcp tools/list")]
    public async Task Surface_MergesPublishedTool_IntoToolsListAndToolsCall()
    {
        var invoker = new CountingInvoker(_ => CompletedHandle(DeterministicReadOnlyOpId));
        var source = new PublishedOperationToolSource(
            Catalog(DeterministicReadOnlyDescriptor()),
            Options.Create(new McpPublishedOperationOptions { Enabled = true }),
            NullLogger<PublishedOperationToolSource>.Instance);

        var surface = new McpDataAccessSurface(
            [],
            [],
            NullLogger<McpDataAccessSurface>.Instance,
            limits: null,
            toolSources: [source]);

        // tools/list advertises the runtime-published tool.
        var listResponse = await surface.DispatchAsync(
            AuthenticatedContext(new ServiceCollection().BuildServiceProvider()),
            Rpc("l1", "tools/list", """{"view":"full"}"""),
            CancellationToken.None);

        listResponse!.Result!.Value.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .Should().Contain("honua_op_geo_summary");

        // tools/call routes to the published tool.
        var services = new ServiceCollection().AddSingleton<IOperationInvoker>(invoker)
            .AddSingleton<IPublishedOperationCache>(new PublishedOperationCache())
            .BuildServiceProvider();
        var callResponse = await surface.DispatchAsync(
            AuthenticatedContext(services),
            Rpc("c1", "tools/call", """{"name":"honua_op_geo_summary","arguments":{"layerId":"7"}}"""),
            CancellationToken.None);

        callResponse!.Error.Should().BeNull();
        callResponse.Result!.Value.GetProperty("isError").GetBoolean().Should().BeFalse();
        callResponse.Result!.Value.GetProperty("structuredContent").GetProperty("status").GetString()
            .Should().Be("Completed");
        invoker.SubmitCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Surface_StaticToolWins_OverDynamicNameCollision()
    {
        // A dynamic source yielding a tool whose name collides with a static tool
        // must not shadow it: the static tool is listed exactly once.
        var staticTool = new StubNamedTool("honua_op_geo_summary");
        var source = new PublishedOperationToolSource(
            Catalog(DeterministicReadOnlyDescriptor()),
            Options.Create(new McpPublishedOperationOptions { Enabled = true }),
            NullLogger<PublishedOperationToolSource>.Instance);

        var surface = new McpDataAccessSurface(
            [staticTool], [], NullLogger<McpDataAccessSurface>.Instance, limits: null, toolSources: [source]);

        var response = await surface.DispatchAsync(
            AuthenticatedContext(new ServiceCollection().BuildServiceProvider()),
            Rpc("l2", "tools/list", """{"view":"full"}"""),
            CancellationToken.None);

        response!.Result!.Value.GetProperty("tools").EnumerateArray()
            .Count(t => t.GetProperty("name").GetString() == "honua_op_geo_summary")
            .Should().Be(1, "the static tool wins a name collision and is listed once");
    }

    // ---- Helpers ---------------------------------------------------------------

    private static OperationDispatcher Dispatcher(
        OperationDescriptor descriptor,
        IOperationExecutor executor,
        OperationPolicyOptions policyOptions)
        => new(
            Catalog(descriptor),
            [executor],
            new ConfigurableOperationPolicyDecisionPoint(Options.Create(policyOptions)),
            TimeProvider.System);

    private static IOperationCatalog Catalog(params OperationDescriptor[] descriptors)
    {
        var catalog = Substitute.For<IOperationCatalog>();
        catalog.GetSnapshotAsync(Arg.Any<CancellationToken>()).Returns(new OperationCatalogSnapshot
        {
            CatalogVersion = "cat-v1",
            GeneratedAt = DateTimeOffset.UnixEpoch,
            ProviderIds = ["test"],
            Operations = descriptors,
        });
        foreach (var descriptor in descriptors)
        {
            catalog.GetDescriptorAsync(descriptor.OperationId, Arg.Any<CancellationToken>())
                .Returns(descriptor);
        }

        return catalog;
    }

    private static DefaultHttpContext Context(
        IOperationInvoker? invoker,
        IPublishedOperationCache? cache = null,
        ILicenseEntitlementService? license = null,
        IAuthorizationService? authorization = null,
        string[]? roles = null,
        string principalName = "agent-x",
        string? tenantId = null,
        ApprovalRequirement? gateApproval = null,
        string[]? scopes = null)
    {
        var services = new ServiceCollection();
        if (invoker is not null)
        {
            services.AddSingleton(invoker);
        }

        if (tenantId is not null)
        {
            var tenantContext = Substitute.For<ITenantContext>();
            tenantContext.TenantId.Returns(tenantId);
            services.AddSingleton(tenantContext);
        }

        services.AddSingleton<IPublishedOperationCache>(cache ?? new PublishedOperationCache());
        services.AddSingleton<IOperationEnvelopeFactory>(new OperationEnvelopeFactory(
            new VolatileOperationInstanceStore(),
            new VolatileOperationAuditLog(),
            TimeProvider.System));
        if (license is not null)
        {
            services.AddSingleton(license);
        }

        if (authorization is not null)
        {
            services.AddSingleton(authorization);
        }

        var authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        approvalEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(gateApproval ?? ApprovalRequirement.NotRequired());
        services.AddSingleton(new OperatorApprovalGate(
            authEvaluator,
            approvalEvaluator,
            NullLogger<OperatorApprovalGate>.Instance));

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, principalName),
            new(ClaimTypes.NameIdentifier, $"subject-{principalName}"),
        };
        claims.AddRange((roles ?? []).Select(r => new Claim(ClaimTypes.Role, r)));
        if (scopes is { Length: > 0 })
        {
            claims.Add(new Claim(OperatorScopeCatalog.ScopeClaimType, string.Join(' ', scopes)));
        }

        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
        };
    }

    private static DefaultHttpContext AuthenticatedContext(IServiceProvider services)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        return context;
    }

    private static ILicenseEntitlementService ProEdition()
    {
        var license = Substitute.For<ILicenseEntitlementService>();
        license.GetSnapshot().Returns(new LicenseSnapshot(
            HonuaEdition.Pro,
            true,
            LicenseValidationState.Valid,
            null,
            null,
            null,
            null,
            [],
            new HashSet<string>(),
            1,
            null));
        return license;
    }

    private static OperationHandle CompletedHandle(string operationId) => new()
    {
        OperationId = operationId,
        OperationInstanceId = "op-done",
        CorrelationId = "corr-done",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Status = OperationHandleStatus.Completed,
        Result = new OperationResultSummary
        {
            Summary = "ok",
            Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["rows"] = "3" },
        },
    };

    private static OperationDescriptor DeterministicReadOnlyDescriptor() => new()
    {
        OperationId = DeterministicReadOnlyOpId,
        ProviderId = "test",
        Title = "Summarize layer",
        Description = "Compute a deterministic summary for a layer.",
        Category = "analysis",
        InputSchema = [Param("layerId", required: true), Param("fields", required: false)],
        OutputSchema = [],
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.None,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.None,
            SideEffectClass = OperationSideEffectClass.ReadOnly,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = false,
        },
    };

    private static OperationDescriptor MutatingDescriptor() => new()
    {
        OperationId = MutatingOpId,
        ProviderId = "test",
        Title = "Export layer",
        Description = "Export a layer, mutating data.",
        Category = "lifecycle",
        InputSchema = [Param("layerId", required: true)],
        OutputSchema = [],
        ExecutionKind = OperationExecutionKind.Job,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.MutatesData,
            Determinism = OperationDeterminism.AiAssisted,
            SupportsDryRun = true,
        },
    };

    private static OperationDescriptor ApprovalFreeMutatingDescriptor() => MutatingDescriptor() with
    {
        ApprovalModel = OperationApprovalModel.None,
    };

    private static OperationDescriptor ServicePublishDescriptor() => DeterministicReadOnlyDescriptor() with
    {
        OperationId = PublishServiceTool.PublishOperationId,
        Title = "Publish service",
    };

    private static OperationDescriptor AdminServerStatusDescriptor() => DeterministicReadOnlyDescriptor() with
    {
        OperationId = "admin.server.status",
        Title = "Read server status",
        Category = "admin",
        Policy = DeterministicReadOnlyDescriptor().Policy with
        {
            Determinism = OperationDeterminism.RuntimeDynamic,
        },
    };

    private static OperationParameterDescriptor Param(string name, bool required) => new()
    {
        Name = name,
        Title = name + " title",
        Required = required,
        Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text },
    };

    private static JsonElement Args(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static McpJsonRpcRequest Rpc(string id, string method, string? paramsJson) => new()
    {
        JsonRpc = "2.0",
        Id = Args(JsonSerializer.Serialize(id)),
        Method = method,
        Params = paramsJson is null ? null : Args(paramsJson),
    };

    private sealed class CapturingInvoker(Func<OperationRequest, OperationPolicyContext, OperationHandle> handler)
        : IOperationInvoker
    {
        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(handler(request, context));
    }

    private sealed class TestApprovalMapper(string operationId) : IOperationApprovalRequestMapper
    {
        public string OperationId => operationId;

        public Honua.Core.Features.ControlPlane.Abstractions.OperationGatewayRequest Map(
            OperationApprovalRequestContext input)
            => new() { Kind = Honua.Core.Features.Guardrails.Domain.OperationClass.AdminConfigChange };

        public OperationApprovalReplayMapping MapReplay(
            Honua.Core.Features.ControlPlane.Abstractions.OperationGatewayRequest request)
            => new() { Request = new OperationRequest { OperationId = OperationId } };
    }

    private sealed class CountingInvoker(Func<OperationRequest, OperationHandle> handler) : IOperationInvoker
    {
        public int SubmitCount { get; private set; }

        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken = default)
        {
            SubmitCount++;
            return Task.FromResult(handler(request));
        }
    }

    private sealed class RecordingExecutor(string operationId) : IOperationExecutor
    {
        public int SubmitCount { get; private set; }

        public string OperationId => operationId;

        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken = default)
        {
            SubmitCount++;
            return Task.FromResult(new OperationHandle
            {
                OperationId = operationId,
                OperationInstanceId = "op-run",
                CorrelationId = "corr-run",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Status = OperationHandleStatus.Completed,
            });
        }

        public Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationStatus
            {
                OperationId = operationId,
                OperationInstanceId = handle.OperationInstanceId,
                CorrelationId = handle.CorrelationId,
                CreatedAt = handle.CreatedAt,
                UpdatedAt = handle.UpdatedAt,
                Status = handle.Status,
            });
    }

    private sealed class StubNamedTool(string name) : IMcpTool
    {
        public string Name => name;

        public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

        public McpToolDescriptor Describe() => new()
        {
            Name = name,
            Description = "static",
            InputSchema = EmptySchema,
        };

        public Task<McpToolsCallResult> InvokeAsync(
            HttpContext httpContext, JsonElement? arguments, CancellationToken cancellationToken)
            => throw new NotImplementedException();

        private static readonly JsonElement EmptySchema = ParseEmpty();

        private static JsonElement ParseEmpty()
        {
            using var document = JsonDocument.Parse("""{"type":"object"}""");
            return document.RootElement.Clone();
        }
    }
}
