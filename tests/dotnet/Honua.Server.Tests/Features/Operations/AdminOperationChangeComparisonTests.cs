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
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationChangeComparisonTests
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
    public void ParseCurrentObject_ApiResponseEnvelope_ExtractsDataProperties()
    {
        var parsed = AdminOperationCurrentSettingsReader.ParseCurrentObject(
            """{"success":true,"data":{"displayField":"old_name","maxScale":50000,"defaultVisibility":true,"minScale":null},"message":null,"timestamp":"2026-12-29T00:00:00Z"}""");

        parsed.Should().NotBeNull();
        parsed!.Should().ContainKey("displayField").WhoseValue.Should().Be("old_name");
        parsed.Should().ContainKey("maxScale").WhoseValue.Should().Be("50000");
        parsed.Should().ContainKey("defaultVisibility").WhoseValue.Should().Be("true");
        parsed.Should().ContainKey("minScale").WhoseValue.Should().BeNull();
        parsed.Should().NotContainKey("success");
        parsed.Should().NotContainKey("data");
    }

    [UnitTest]
    public void ParseCurrentObject_FailedOrNullDataApiResponseEnvelope_ReturnsNull()
    {
        AdminOperationCurrentSettingsReader.ParseCurrentObject(
            """{"success":false,"data":{"displayField":"old_name"},"message":"error"}""")
            .Should().BeNull();
        AdminOperationCurrentSettingsReader.ParseCurrentObject(
            """{"success":false,"message":"error"}""")
            .Should().BeNull();
        AdminOperationCurrentSettingsReader.ParseCurrentObject(
            """{"success":true,"data":null,"message":null}""")
            .Should().BeNull();
    }

    [UnitTest]
    public async Task EnrichDiffAsync_ApiResponseWrappedCurrentSettings_ShowsLiveBeforeAndAfterValues()
    {
        const string wrappedResponse =
            """{"success":true,"data":{"storageLayerId":15,"displayField":"old_name","maxScale":50000,"defaultVisibility":true},"message":null,"timestamp":"2026-12-29T00:00:00Z"}""";

        using var handler = new StubJsonMessageHandler(wrappedResponse);
        using var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(AdminApiOperationExecutor.HttpClientName).Returns(httpClient);
        await using var services = new ServiceCollection()
            .AddSingleton(httpClientFactory)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Connection.LocalPort = 5000;
        httpContext.Request.Host = new HostString("localhost", 5000);
        httpContext.Request.Headers["X-API-Key"] = "test-api-key";

        var proposal = CreateDisplaySetProposal();
        string[] storedDiff = ["Mode: apply", "Target operation: admin.layer.display.set", "stale line"];

        var enriched = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(proposal, storedDiff, httpContext);

        enriched.Should().Contain("\"displayField\": current \"old_name\" -> new \"new_name\"");
        enriched.Should().Contain("\"maxScale\": current 50000 -> new 25000");
        enriched.Should().NotContain(line => line.Contains("\"defaultVisibility\"", StringComparison.Ordinal));
        enriched.Should().NotContain(line => line.Contains("(none)", StringComparison.Ordinal));
    }

    private static OperationProposal CreateDisplaySetProposal()
    {
        var payload = new AdminApiOperationApprovalPayload
        {
            OperationId = "admin.layer.display.set",
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["storageLayerId"] = "15",
                ["displayField"] = "new_name",
                ["maxScale"] = "25000",
                ["defaultVisibility"] = "true",
            },
        };
        var now = DateTimeOffset.UtcNow;
        return new OperationProposal
        {
            ProposalId = "prop-1",
            OperationId = "admin.layer.display.set",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            Plan = new OperationProposalPlan
            {
                ExecutionPayload = JsonSerializer.Serialize(
                    payload,
                    AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
            },
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private sealed class StubJsonMessageHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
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
