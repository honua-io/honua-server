// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Grpc.Core;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Spec.Abstractions;
using Honua.Core.Features.Spec.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.MultiTenancy;
using Honua.Plugins;
using Honua.Plugins.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Routing;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Admin.Share;
using Honua.Server.Features.AgentWorkspace;
using Honua.Server.Features.Geoprocessing.CustomCode;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Features.Infrastructure.SecurityState;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Orchestration;
using Honua.Server.Features.Plugins;
using Honua.Server.Features.Spec;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Proto = Geospatial.V1;
using Xunit;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.Admin)]
public sealed class AuditFixServer_Batch1AuthOpsTests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task AUTH04_NetworkTopologyLifecycleGroups_DenyTenantBoundAdmin403()
    {
        using var host = await StartTenantBoundAdminHostAsync(
            services =>
            {
                services.AddSingleton(Substitute.For<INetworkTopologyEditStore>());
                services.AddSingleton(Substitute.For<INetworkTopologyGenerationStore>());
                services.AddSingleton(Substitute.For<INetworkTopologyRebuildStore>());
                services.AddSingleton(Substitute.For<INetworkTopologyPromotionStore>());
            },
            endpoints =>
            {
                endpoints.MapNetworkTopologyEditAdminEndpoints();
                endpoints.MapNetworkTopologyRebuildAdminEndpoints();
                endpoints.MapNetworkTopologyPromotionAdminEndpoints();
            });

        using var client = host.GetTestClient();
        var genResp = await client.GetAsync("/api/v1/admin/network-datasets/roads/generations");
        var rebuildResp = await client.GetAsync("/api/v1/admin/network-datasets/roads/generations/1/rebuild/1");
        var promoResp = await client.GetAsync("/api/v1/admin/network-datasets/roads/promotions");

        genResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        rebuildResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        promoResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await genResp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void AUTH05_RuntimeServerSettingsMerge_ClearsBasemapTokenOnOriginChangeWithoutNewToken()
    {
        var saved = new RuntimeServerSettings
        {
            DefaultBasemapUrl = "https://tiles.trusted.example/{z}/{x}/{y}.png?key={token}",
            BasemapToken = "super-secret-token",
        };

        var redirected = RuntimeServerSettingsEndpoints.Merge(
            new UpdateServerSettingsRequest
            {
                DefaultBasemapUrl = "https://attacker.example/exfil/{z}/{x}/{y}.png?stolen={token}",
            },
            saved);
        redirected.BasemapToken.Should().BeNull();

        var sameOrigin = RuntimeServerSettingsEndpoints.Merge(
            new UpdateServerSettingsRequest
            {
                DefaultBasemapUrl = "https://tiles.trusted.example/v2/{z}/{x}/{y}.png?key={token}",
            },
            saved);
        sameOrigin.BasemapToken.Should().Be("super-secret-token");

        var replaced = RuntimeServerSettingsEndpoints.Merge(
            new UpdateServerSettingsRequest
            {
                DefaultBasemapUrl = "https://tiles.newprovider.example/{z}/{x}/{y}.png?key={token}",
                BasemapToken = "new-provider-token",
            },
            saved);
        replaced.BasemapToken.Should().Be("new-provider-token");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task AUTH06_MetadataPrevalidationEndpoints_DeniesTenantBoundAdmin403()
    {
        using var host = await StartTenantBoundAdminHostAsync(
            services => services.AddSingleton(Substitute.For<IMetadataCompatibilityPrevalidationService>()),
            endpoints => endpoints.MapMetadataPrevalidationEndpoints());

        using var client = host.GetTestClient();
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var resp = await client.PostAsync("/api/v1/admin/metadata/prevalidate", content);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await resp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task AUTH07_ShareAdminPerItemTrafficEndpoints_DenyTenantBoundAdmin403()
    {
        using var host = await StartTenantBoundAdminHostAsync(
            services =>
            {
                services.AddSingleton(Substitute.For<IShareExportStore>());
                services.AddSingleton(Substitute.For<IShareTrafficStore>());
                services.AddSingleton(TimeProvider.System);
            },
            endpoints => endpoints.MapShareAdminEndpoints());

        using var client = host.GetTestClient();
        var summaryResp = await client.GetAsync("/api/v1/admin/services/tenant-b-svc/layers/0/share/traffic");
        var seriesResp = await client.GetAsync("/api/v1/admin/services/tenant-b-svc/layers/0/share/traffic/series");

        summaryResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        seriesResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await summaryResp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task JOB06_AdminLoopbackExecutors_RejectDotSegmentPathTraversal()
    {
        var connectDefinition = AdminConnectImportOperationCatalog.Definitions
            .First(d => d.Path.Contains("{schema}", StringComparison.Ordinal) && d.Path.Contains("{table}", StringComparison.Ordinal));
        var connectExecutor = new AdminConnectImportOperationExecutor(
            connectDefinition,
            new AdminConnectImportDependencies
            {
                HttpClientFactory = Substitute.For<IHttpClientFactory>(),
                HttpContextAccessor = new HttpContextAccessor(),
                AdminApiKeyStore = Substitute.For<IAdminApiKeyStore>(),
                Clock = TimeProvider.System,
                LineageAttestationStore = new OperationLineageAttestationStore(TimeProvider.System),
                SecretReferences = Substitute.For<IRequestSecretReferenceResolver>(),
            });

        var traversalRequest = new OperationRequest
        {
            OperationId = connectDefinition.OperationId,
            Parameters = new Dictionary<string, string?>
            {
                ["connectionId"] = Guid.NewGuid().ToString("D"),
                ["schema"] = "..",
                ["table"] = ".",
            },
        };

        var connectValidation = await connectExecutor.ValidateAsync(traversalRequest);
        connectValidation.IsValid.Should().BeFalse();
        connectValidation.Messages.Should().Contain(m => m.Contains("dot segment", StringComparison.OrdinalIgnoreCase));

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.LocalPort = 8080;
        var keyStore = Substitute.For<IAdminApiKeyStore>();
        var connectExecutorWithContext = new AdminConnectImportOperationExecutor(
            connectDefinition,
            new AdminConnectImportDependencies
            {
                HttpClientFactory = Substitute.For<IHttpClientFactory>(),
                HttpContextAccessor = new HttpContextAccessor { HttpContext = httpContext },
                AdminApiKeyStore = keyStore,
                Clock = TimeProvider.System,
                LineageAttestationStore = new OperationLineageAttestationStore(TimeProvider.System),
                SecretReferences = Substitute.For<IRequestSecretReferenceResolver>(),
            });
        var submitAct = () => connectExecutorWithContext.SubmitAsync(
            traversalRequest,
            new OperationPolicyContext { PrincipalId = "admin", ApprovedProposalId = "prop-1" });
        await submitAct.Should().ThrowAsync<ArgumentException>();

        var operateDef = AdminOperateOperationCatalog.Definitions.First(d => d.Path.Contains('{'));
        var operateDesc = AdminOperateOperationCatalog.Descriptors.Single(d => d.OperationId == operateDef.OperationId);
        var routeParam = operateDef.Path.Split('/').First(s => s.StartsWith('{') && s.EndsWith('}'))[1..^1];
        var operateExecutor = new AdminOperateOperationExecutor(
            operateDef,
            operateDesc,
            Substitute.For<IHttpClientFactory>(),
            new HttpContextAccessor { HttpContext = httpContext },
            keyStore,
            TimeProvider.System,
            new OperationLineageAttestationStore(TimeProvider.System));

        var opValidation = await operateExecutor.ValidateAsync(new OperationRequest
        {
            OperationId = operateDef.OperationId,
            Parameters = new Dictionary<string, string?> { [routeParam] = ".." },
        });
        opValidation.IsValid.Should().BeFalse();
        opValidation.Messages.Should().Contain(m => m.Contains("dot segment", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void JOB07_CustomCodeArtifactEndpoints_SeparatesUploadAndDownloadSemaphores()
    {
        var type = typeof(CustomCodeArtifactEndpoints);
        var uploadField = type.GetField("UploadSpoolSemaphore", BindingFlags.NonPublic | BindingFlags.Static);
        var downloadField = type.GetField("DownloadSpoolSemaphore", BindingFlags.NonPublic | BindingFlags.Static);

        uploadField.Should().NotBeNull("UploadAsync must use a dedicated upload spool semaphore");
        downloadField.Should().NotBeNull("DownloadAsync must use a dedicated download spool semaphore");

        var uploadSemaphore = (SemaphoreSlim)uploadField!.GetValue(null)!;
        var downloadSemaphore = (SemaphoreSlim)downloadField!.GetValue(null)!;
        ReferenceEquals(uploadSemaphore, downloadSemaphore).Should().BeFalse(
            "slow client downloads must not share a semaphore with worker uploads");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task JOB10_WorkflowScheduler_ThrowingNoticeSinkDoesNotAbortRefusalOrTick()
    {
        var start = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(start.AddMinutes(65));

        var wfInvalid1 = new WorkflowDefinition
        {
            WorkflowId = "wf-invalid-1",
            Name = "Invalid Scheduled Workflow 1",
            Steps = [],
            Trigger = new WorkflowTrigger
            {
                Kind = WorkflowTriggerKind.Cron,
                CronExpression = "0 * * * *",
                Enabled = true,
            },
            CreatedAt = start,
            UpdatedAt = start,
        };

        var wfInvalid2 = new WorkflowDefinition
        {
            WorkflowId = "wf-invalid-2",
            Name = "Invalid Scheduled Workflow 2",
            Steps = [],
            Trigger = new WorkflowTrigger
            {
                Kind = WorkflowTriggerKind.Cron,
                CronExpression = "0 * * * *",
                Enabled = true,
            },
            CreatedAt = start,
            UpdatedAt = start,
        };

        var defStore = Substitute.For<IWorkflowDefinitionStore>();
        defStore.ListScheduledAsync(Arg.Any<CancellationToken>()).Returns([wfInvalid1, wfInvalid2]);
        defStore.GetAsync("wf-invalid-1", Arg.Any<CancellationToken>()).Returns(wfInvalid1);
        defStore.GetAsync("wf-invalid-2", Arg.Any<CancellationToken>()).Returns(wfInvalid2);
        defStore.TryClaimScheduleFireAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        defStore.GetScheduleCursorAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((DateTimeOffset?)null);

        var runStore = Substitute.For<IWorkflowRunStore>();
        runStore.TryCreateAsync(Arg.Any<WorkflowRun>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        var progressStore = Substitute.For<IUniversalProgressStore>();
        var jobExecutor = Substitute.For<IWorkflowJobExecutor>();

        var notices = Substitute.For<IOpsNoticeSink>();
        notices.RaiseAsync(Arg.Any<OpsNotice>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Simulated notice sink outage"));

        var engine = new WorkflowOrchestrationEngine(
            runStore,
            defStore,
            jobExecutor,
            progressStore,
            clock,
            NullLogger<WorkflowOrchestrationEngine>.Instance);
        using var scheduler = new WorkflowSchedulerBackgroundService(
            defStore,
            engine,
            clock,
            NullLogger<WorkflowSchedulerBackgroundService>.Instance)
        {
            Notices = notices,
        };

        var act = () => scheduler.TickAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        // Both workflows must have their pending cursor written and be claimed without TickAsync aborting.
        await defStore.Received(1).SetPendingScheduleCursorAsync("wf-invalid-1", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await defStore.Received(1).TryClaimScheduleFireAsync("wf-invalid-2", Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await defStore.Received(1).SetPendingScheduleCursorAsync("wf-invalid-2", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task AI02_PluginCustomEndpoints_ReadsChunkedBodyWithoutContentLength()
    {
        using var host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddLogging();
                        services.AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Enterprise));
                        services.AddSingleton<IAuditLog, NullAuditLog>();
                        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?> { ["Plugins:Enabled"] = "true" })
                            .Build();
                        services.AddHonuaPlugins(configuration, p => p.Add<EchoBodyPlugin>());
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapHonuaPluginEndpoints());
                    });
            })
            .Build();
        await host.StartAsync();

        var server = host.GetTestServer();
        var ctx = await server.SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Post;
            c.Request.Path = "/plugins/echo/body";
            c.Request.ContentLength = null;
            c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"hello\":\"chunked\"}"));
        });

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        using var reader = new StreamReader(ctx.Response.Body, Encoding.UTF8);
        (await reader.ReadToEndAsync()).Should().Be("{\"hello\":\"chunked\"}");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task INFRA01_GrpcApplySpec_EnforcesAgentGuardrailPolicy()
    {
        var planner = Substitute.For<ISpecPlanner>();
        planner.PlanAsync(Arg.Any<CanonicalSpecDocument>(), Arg.Any<CancellationToken>())
            .Returns(new SpecPlan
            {
                PlanId = "plan-1",
                GrammarVersion = "1.0",
                ProcessFamilyVersion = "1.0",
                Nodes = [],
                Warnings = [],
            });
        var applyEngine = Substitute.For<ISpecApplyEngine>();
        var guardrailPolicy = Substitute.For<IAgentGuardrailPolicy>();
        guardrailPolicy.Evaluate(Arg.Any<AgentOperationDescriptor>())
            .Returns(new AgentGuardrailDecision
            {
                Level = AgentGuardrailLevel.Approval,
                Edition = HonuaEdition.Enterprise,
                RequiresApproval = true,
                RequiresValidation = true,
            });

        var entitlements = Substitute.For<ILicenseEntitlementService>();
        entitlements.CheckEntitlement(FeatureCatalog.AiSpecApplyKey)
            .Returns(new LicenseEntitlementDecision(
                FeatureCatalog.AiSpecApplyKey,
                IsActive: true,
                HonuaEdition.Pro,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                string.Empty));
        entitlements.CheckEntitlement(FeatureCatalog.AiOperationsKey)
            .Returns(new LicenseEntitlementDecision(
                FeatureCatalog.AiOperationsKey,
                IsActive: false,
                HonuaEdition.Community,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                "upgrade required"));
        entitlements.CheckEntitlement(FeatureCatalog.AiApprovalWorkflowsKey)
            .Returns(new LicenseEntitlementDecision(
                FeatureCatalog.AiApprovalWorkflowsKey,
                IsActive: false,
                HonuaEdition.Community,
                LicenseValidationState.Valid,
                HonuaEdition.Enterprise,
                "upgrade required"));

        await using var services = new ServiceCollection()
            .AddSingleton(guardrailPolicy)
            .AddSingleton(entitlements)
            .BuildServiceProvider();

        var service = new HonuaSpecService(planner, applyEngine, services);
        var stream = Substitute.For<IServerStreamWriter<Proto.ApplySpecEvent>>();
        var callContext = new TestServerCallContext(services);
        var request = new Proto.ApplySpecRequest
        {
            Document = new Proto.CanonicalSpecDocument
            {
                GrammarVersion = "1.0",
                ProcessFamilyVersion = "1.0",
            },
        };

        var act = () => service.ApplySpec(request, stream, callContext);

        (await act.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        await applyEngine.DidNotReceive().StartAsync(
            Arg.Any<CanonicalSpecDocument>(),
            Arg.Any<SpecApplyOptions>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void INFRA03_PostgresOAuthClientStore_HasNoRetainedInMemoryMintingField()
    {
        var fields = typeof(PostgresOAuthClientStore)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        fields.Should().NotContain(
            f => typeof(IOAuthClientStore).IsAssignableFrom(f.FieldType),
            "PostgresOAuthClientStore must not hold a singleton in-memory store that retains minted OAuthClientRecords and SecretHashes");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void INFRA04_ConfigurationRuntimeMiddleware_ExemptsHealthzReady()
    {
        ConfigurationRuntimeMiddleware.IsExemptHealthPath(new PathString("/healthz/ready")).Should().BeTrue();
        ConfigurationRuntimeMiddleware.IsExemptHealthPath(new PathString("/healthz/ready/")).Should().BeTrue();
        ConfigurationRuntimeMiddleware.IsExemptHealthPath(new PathString("/healthz/live")).Should().BeTrue();
        ConfigurationRuntimeMiddleware.IsExemptHealthPath(new PathString("/healthz/deep")).Should().BeTrue();
        ConfigurationRuntimeMiddleware.IsExemptHealthPath(new PathString("/api/v1/admin/services")).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task INFRA07_McpPlatformOpsReader_ProposeMetadataRelease_BlocksTenantBoundAdmin()
    {
        var auth = Substitute.For<IAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        var scopeAuth = Substitute.For<IOperatorScopeAuthorizer>();
        scopeAuth.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorResourceType>(), Arg.Any<OperatorOperation>())
            .Returns(OperatorScopeDecision.Allowed());
        var options = Substitute.For<IOptionsMonitor<ControlPlaneOptions>>();
        options.CurrentValue.Returns(new ControlPlaneOptions());

        await using var services = new ServiceCollection()
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        var reader = new McpPlatformOpsReader(
            options,
            null!,
            auth,
            scopeAuth,
            services);

        var tenantAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "tenant-admin-1"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("tenant_id", "tenant-a"),
        ], "Bearer"));

        var act = () => reader.ProposeMetadataReleaseAsync(
            tenantAdmin,
            new McpMetadataReleaseMutationArgument
            {
                PackageId = "pkg-1",
                TargetEnvironment = "prod",
                ResourceSemanticId = "res-1",
                NewFieldName = "f1",
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task INFRA08_McpOpsObservabilityReader_EnforcesPlatformAdminAlertIsolationAndAdminPolicy()
    {
        var health = Substitute.For<IOpsHealthSnapshotService>();
        var findings = Substitute.For<IOpsFindingsEvidenceSource>();
        var operateEvents = Substitute.For<IOperateEventFeed>();
        var alertQuery = Substitute.For<IAlertEventQuery>();

        var auth = Substitute.For<IAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), AuthenticationExtensions.OpsReadPolicy)
            .Returns(AuthorizationResult.Success());
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), AuthenticationExtensions.AdminPolicy)
            .Returns(AuthorizationResult.Failed());

        await using var services = new ServiceCollection()
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = true }))
            .AddSingleton(alertQuery)
            .BuildServiceProvider();

        var reader = new McpOpsObservabilityReader(health, findings, operateEvents, auth, services);

        var tenantAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "tenant-admin-1"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("tenant_id", "tenant-a"),
        ], "Bearer"));

        await FluentActions.Awaiting(() => reader.GetOpsHealthAsync(tenantAdmin, CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>();

        await using var disabledTenantServices = new ServiceCollection()
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = false }))
            .AddSingleton(alertQuery)
            .BuildServiceProvider();
        var readerDisabledMt = new McpOpsObservabilityReader(health, findings, operateEvents, auth, disabledTenantServices);
        await FluentActions.Awaiting(() => readerDisabledMt.ListAlertEventsAsync(tenantAdmin, new McpAlertEventsArgument(), CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>();

        var platformOpsReader = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "ops-reader-1"),
            new Claim(ClaimTypes.Role, "platform_admin"),
        ], "Bearer"));
        await FluentActions.Awaiting(() => reader.ListOperateEventsAsync(platformOpsReader, new McpOperateEventsArgument(), CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task NLQ01_AgentWorkspaceAuthorization_MarksAgentPrincipalAsDelegated()
    {
        var roleStore = new InMemoryRoleStore();
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IRoleStore>(roleStore)
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { RoleClaimType = "roles" }))
            .AddSingleton<IOperatorAuthorizationEvaluator, OperatorAuthorizationEvaluator>()
            .BuildServiceProvider();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentWorkspace:EnvironmentId"] = "studio-env-test" })
            .Build();
        var authorization = new AgentWorkspaceAuthorization(
            new AgentWorkspaceIdentityStore(database: null),
            configuration,
            new OperatorScopeAuthorizer());

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-agent-1"),
            new Claim("iss", "https://idp.example"),
            new Claim("roles", "admin"),
            new Claim(ClaimTypes.Role, "agent"),
        ], "Oidc"));

        var context = new DefaultHttpContext
        {
            User = principal,
            RequestServices = provider,
        };
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AgentWorkspaceScope(OperatorResourceType.Workspace, OperatorOperation.Read)),
            "test-workspace"));

        var access = await authorization.ResolveCallerAsync(context);

        access.Delegated.Should().BeTrue();
    }

    private static async Task<IHost> StartTenantBoundAdminHostAsync(
        Action<IServiceCollection> configureServices,
        Action<IEndpointRouteBuilder> mapEndpoints)
    {
        var host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddLogging();
                        services.AddApiVersioning();
                        services.AddAuthorization(options =>
                        {
                            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireAuthenticatedUser());
                        });
                        services.AddSingleton<IOptions<TenantContextOptions>>(
                            Options.Create(new TenantContextOptions { Enabled = true }));
                        configureServices(services);
                    })
                    .Configure(app =>
                    {
                        app.Use(async (context, next) =>
                        {
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                            [
                                new Claim(ClaimTypes.NameIdentifier, "tenant-admin-1"),
                                new Claim(ClaimTypes.Role, "admin"),
                                new Claim("tenant_id", "tenant-a"),
                            ], "Bearer"));
                            await next().ConfigureAwait(false);
                        });
                        app.UseRouting();
                        app.UseAuthorization();
                        app.UseEndpoints(mapEndpoints);
                    });
            })
            .Build();

        await host.StartAsync();
        return host;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Plugin("echo-body", "1.0.0", Capabilities = PluginCapability.CustomEndpoints)]
    public sealed class EchoBodyPlugin : ICustomEndpoint
    {
        public string Pattern => "echo/body";
        public IReadOnlyList<string> Methods => [HttpMethods.Post];
        public bool RequiresAuthorization => false;

        public ValueTask<PluginEndpointResponse> HandleAsync(PluginEndpointRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PluginEndpointResponse(
                200,
                "application/json",
                request.Body,
                ImmutableDictionary<string, string?>.Empty));
    }

    private sealed class TestServerCallContext : ServerCallContext
    {
        private readonly Dictionary<object, object> _userState = [];

        public TestServerCallContext(IServiceProvider services)
        {
            _userState["__HttpContext"] = new DefaultHttpContext { RequestServices = services };
        }

        protected override IDictionary<object, object> UserStateCore => _userState;
        protected override string MethodCore => "/geospatial.v1.SpecService/ApplySpec";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "ipv4:127.0.0.1:1234";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("test", new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
