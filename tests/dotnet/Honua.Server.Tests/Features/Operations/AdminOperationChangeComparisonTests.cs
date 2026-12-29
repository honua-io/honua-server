// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class AdminOperationChangeComparisonTests
{
    [UnitTest]
    public void Update_ShowsCurrentBesideNewAndOmitsUnchangedSettings()
    {
        var request = Request(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["title"] = "Parcels v2",
            ["description"] = "Same",
            ["maxRecordCount"] = "2000",
        });
        var context = new AdminOperationChangeContext
        {
            CurrentValues = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["title"] = "Parcels v1",
                ["description"] = "Same",
                ["maxRecordCount"] = "1000",
            },
        };

        var plan = AdminOperationReview.CreateWithChanges(new AdminOperationReviewRequest
        {
            Descriptor = Descriptor(request.Parameters.Keys),
            Request = request,
            Context = PolicyContext(),
            Method = "PUT",
            Path = "/metadata/layers/15/display",
            Risk = ProposalRiskLevel.Medium,
            Payload = "{}",
            ChangeContext = context,
        });

        plan.Diff.Should().Contain("\"title\": current \"Parcels v1\" -> new \"Parcels v2\"");
        plan.Diff.Should().Contain("\"maxRecordCount\": current \"1000\" -> new \"2000\"");
        plan.Diff.Should().NotContain(line => line.Contains("\"description\"", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Update_WhenNoSettingsChange_ReportsNoChanges()
    {
        var request = Request(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["title"] = "Same",
        });
        var context = new AdminOperationChangeContext
        {
            CurrentValues = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["title"] = "Same",
            },
        };

        var plan = AdminOperationReview.CreateWithChanges(new AdminOperationReviewRequest
        {
            Descriptor = Descriptor(request.Parameters.Keys),
            Request = request,
            Context = PolicyContext(),
            Method = "PUT",
            Path = "/metadata/layers/15/display",
            Risk = ProposalRiskLevel.Medium,
            Payload = "{}",
            ChangeContext = context,
        });

        plan.Diff.Should().Contain(AdminOperationChangeComparison.NoChangesLine);
    }

    [UnitTest]
    public void Create_StatesThereIsNoCurrentValue()
    {
        var request = Request(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["name"] = "planning",
        }, operationId: "folder.create");

        var plan = AdminOperationReview.Create(
            Descriptor(request.Parameters.Keys, operationId: "folder.create", title: "Create folder"),
            request,
            PolicyContext(),
            "POST",
            "/folders",
            ProposalRiskLevel.Medium,
            "{}");

        plan.Diff.Should().Contain(AdminOperationChangeComparison.CreateHeader);
        plan.Diff.Should().Contain("\"name\": (no current value) -> new \"planning\"");
    }

    [UnitTest]
    public void Update_WhenCurrentValueChangedAfterProposal_DoesNotPresentOldValueAsCurrent()
    {
        var request = Request(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["title"] = "Parcels v3",
            ["description"] = "Updated",
        });
        var context = new AdminOperationChangeContext
        {
            ProposedSnapshotValues = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["title"] = "Parcels v1",
                ["description"] = "Initial",
            },
            CurrentValues = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["title"] = "Parcels v2",
                ["description"] = "Initial",
            },
        };

        var plan = AdminOperationReview.CreateWithChanges(new AdminOperationReviewRequest
        {
            Descriptor = Descriptor(request.Parameters.Keys),
            Request = request,
            Context = PolicyContext(),
            Method = "PUT",
            Path = "/metadata/layers/15/display",
            Risk = ProposalRiskLevel.Medium,
            Payload = "{}",
            ChangeContext = context,
        });

        plan.Diff.Should().Contain("\"title\": changed since proposal (now \"Parcels v2\") -> new \"Parcels v3\"");
        plan.Diff.Should().NotContain(line => line.Contains("Parcels v1", StringComparison.Ordinal));
        plan.Diff.Should().Contain("\"description\": current \"Initial\" -> new \"Updated\"");
    }

    [UnitTest]
    public void Update_WhenCurrentValuesUnavailable_DoesNotPresentSnapshotAsCurrent()
    {
        var request = Request(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["title"] = "Parcels v3",
        });
        var context = new AdminOperationChangeContext
        {
            ProposedSnapshotValues = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["title"] = "Parcels v1",
            },
            CurrentValuesUnavailable = true,
        };

        var plan = AdminOperationReview.CreateWithChanges(new AdminOperationReviewRequest
        {
            Descriptor = Descriptor(request.Parameters.Keys),
            Request = request,
            Context = PolicyContext(),
            Method = "PUT",
            Path = "/metadata/layers/15/display",
            Risk = ProposalRiskLevel.Medium,
            Payload = "{}",
            ChangeContext = context,
        });

        plan.Diff.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        plan.Diff.Should().Contain("\"title\": current unavailable -> new \"Parcels v3\"");
        plan.Diff.Should().NotContain(line => line.Contains("Parcels v1", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Update_RedactsSensitiveCurrentAndNewValues()
    {
        var request = Request(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["apiKey"] = "new-secret",
        });
        var context = new AdminOperationChangeContext
        {
            CurrentValues = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["apiKey"] = "old-secret",
            },
        };

        var plan = AdminOperationReview.CreateWithChanges(new AdminOperationReviewRequest
        {
            Descriptor = Descriptor(request.Parameters.Keys),
            Request = request,
            Context = PolicyContext(),
            Method = "PUT",
            Path = "/services/demo/settings",
            Risk = ProposalRiskLevel.Medium,
            Payload = "{}",
            ChangeContext = context,
        });

        plan.Diff.Should().Contain("\"apiKey\": current [redacted] -> new [redacted]");
        plan.Diff.Should().NotContain(line => line.Contains("old-secret", StringComparison.Ordinal) || line.Contains("new-secret", StringComparison.Ordinal));
    }

    [UnitTest]
    public void FindPairedGet_MatchesExactGetOperationAndSkipsRawBody()
    {
        AdminOperationCurrentSettingsReader.FindPairedGet("admin.layer.display.set")?.OperationId
            .Should().Be("admin.layer.display.get");
        AdminOperationCurrentSettingsReader.FindPairedGet("admin.layer.popup-info.set")
            .Should().BeNull();
        AdminOperationCurrentSettingsReader.FindPairedGet("folder.create")
            .Should().BeNull();
    }

    [UnitTest]
    public void ParseCurrentObject_PreservesStringsNullsAndRawJsonValues()
    {
        var parsed = AdminOperationCurrentSettingsReader.ParseCurrentObject(
            "{\"title\":\"Parcels\",\"empty\":null,\"maxRecordCount\":1000,\"enabled\":true}");

        parsed.Should().NotBeNull();
        parsed!["title"].Should().Be("Parcels");
        parsed["empty"].Should().BeNull();
        parsed["maxRecordCount"].Should().Be("1000");
        parsed["enabled"].Should().Be("true");
        AdminOperationCurrentSettingsReader.ExtractRouteTokens("/metadata/layers/{storageLayerId}/display")
            .Should().Equal("storageLayerId");
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WithBrowserSessionCookieOnly_MintsScopedLoopbackCredentialAndShowsCurrentValues()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, "{\"displayField\":\"old_name\"}");
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);
        string[] storedDiff = ["Mode: execute", "Target operation: PUT /api/v1/admin/metadata/layers/15/display", "\"displayField\": \"new_name\""];

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDisplaySetProposal(),
            storedDiff,
            harness.Context);

        result.Should().Contain("\"displayField\": current \"old_name\" -> new \"new_name\"");
        var keys = await apiKeyStore.ListAsync(CancellationToken.None);
        keys.Should().ContainSingle();
        keys[0].Permissions.Should().Contain(
            AdminApiKeyPermission.CreateApprovedOperationGrant("GET", "/api/v1/admin/metadata/layers/15/display"));
        keys[0].RevokedAt.Should().NotBeNull();
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenCurrentSettingsReadFails_SurfacesUnavailableIndicator()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, null, HttpStatusCode.ServiceUnavailable);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);
        string[] storedDiff = ["Mode: execute", "Target operation: PUT /api/v1/admin/metadata/layers/15/display", "\"displayField\": \"new_name\""];

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDisplaySetProposal(),
            storedDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        result.Should().Contain("\"displayField\": current unavailable -> new \"new_name\"");
        var keys = await apiKeyStore.ListAsync(CancellationToken.None);
        keys.Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
    }

    private static SessionLoopbackHarness CreateSessionLoopbackHarness(HttpMessageHandler handler, IAdminApiKeyStore apiKeyStore)
    {
        var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(AdminApiOperationExecutor.HttpClientName).Returns(httpClient);
        var services = new ServiceCollection()
            .AddSingleton(httpClientFactory)
            .AddSingleton(apiKeyStore)
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.LocalPort = 5000;
        context.Request.Host = new HostString("localhost", 5000);
        context.Request.Headers.Cookie = $"{AdminAuthSessionStore.AuthSessionCookieName}=browser-session-token";
        return new SessionLoopbackHarness(httpClient, services, context);
    }

    private static OperationProposal CreateDisplaySetProposal()
    {
        var payload = new AdminApiOperationApprovalPayload
        {
            OperationId = "admin.layer.display.set",
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { ["storageLayerId"] = "15", ["displayField"] = "new_name" },
        };
        var now = DateTimeOffset.UtcNow;
        return new OperationProposal
        {
            ProposalId = "prop-session-1",
            OperationId = "admin.layer.display.set",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            Plan = new OperationProposalPlan
            {
                ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
            },
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private sealed class SessionLoopbackHarness(HttpClient client, ServiceProvider services, DefaultHttpContext context) : IAsyncDisposable
    {
        public DefaultHttpContext Context { get; } = context;

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return services.DisposeAsync();
        }
    }

    private sealed class AuthenticatedLoopbackHandler(IAdminApiKeyStore apiKeyStore, string? responseJson, HttpStatusCode? forcedStatus = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (forcedStatus.HasValue) return new HttpResponseMessage(forcedStatus.Value);
            if (!request.Headers.TryGetValues("X-API-Key", out var keys)
                || keys.FirstOrDefault() is not { Length: > 0 } key
                || await apiKeyStore.ValidateAsync(key, cancellationToken).ConfigureAwait(false) is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson ?? "{}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static OperationRequest Request(
        IReadOnlyDictionary<string, string?> parameters,
        string operationId = "admin.layer.display.set") => new()
        {
            OperationId = operationId,
            Parameters = new Dictionary<string, string?>(parameters, StringComparer.Ordinal),
        };

    private static OperationPolicyContext PolicyContext() => new()
    {
        OperationInstanceId = "opinst-1",
        CorrelationId = "corr-1",
        PrincipalId = "operator-1",
    };

    private static OperationDescriptor Descriptor(
        IEnumerable<string> parameterNames,
        string operationId = "admin.layer.display.set",
        string title = "Set layer display") => new()
        {
            OperationId = operationId,
            ProviderId = "test",
            Title = title,
            Description = title,
            Category = "admin",
            ExecutionKind = OperationExecutionKind.Synchronous,
            ApprovalModel = OperationApprovalModel.OperatorGate,
            InputSchema = parameterNames.Select(name => new OperationParameterDescriptor
            {
                Name = name,
                Title = name,
                Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text },
            }).ToArray(),
            Policy = new OperationPolicyMetadata
            {
                BlastRadiusClass = OperationBlastRadiusClass.ResourceScope,
                SideEffectClass = OperationSideEffectClass.MutatesMetadata,
                Determinism = OperationDeterminism.RuntimeDynamic,
                SupportsDryRun = false,
            },
        };
}
