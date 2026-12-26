// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

// A person approves a change that the review shows in full.
public sealed partial class ProposalEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("GET /api/v1/admin/proposals/{id}/approval-review")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_LayerSettingsWithACredential_ShowsTheOtherSettings()
    {
        var renderer = new { type = "uniqueValue", field1 = "status", uniqueValueInfos = new[] { new { value = "open", label = "token=c2VjcmV0" }, new { value = "closed", label = "Closed sites" } } };

        var (shown, warnings) = await ReviewAndApproveAsync(SettingsPayload(JsonSerializer.Serialize(new { renderer })));

        warnings.Should().Equal("1 credential value is replaced with [REDACTED].");
        shown.Should().Contain("Closed sites").And.Contain("token=[REDACTED]").And.NotContain("c2VjcmV0");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("GET /api/v1/admin/proposals/{id}/approval-review")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_ChangeWithoutACredential_ShowsItAsProposed()
    {
        var payload = SettingsPayload("""{"popupInfo":{"title":"Closed sites"}}""");

        var (shown, warnings) = await ReviewAndApproveAsync(payload);

        JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(shown), JsonSerializer.Deserialize<JsonElement>(payload)).Should().BeTrue();
        warnings.Should().BeEmpty();
    }

    [IntegrationTheory]
    [InlineData("""{"popupInfo":{"title":"token={\"size\":2}"}}""", null)]
    [InlineData("""{"popupInfo":{"title":"token=first then the rest of the title"}}""", null)]
    [InlineData("""{"popupInfo":{"title":"token=first then the rest of the title"}}""", "admin.layer.popup-info.set")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("GET /api/v1/admin/proposals/{id}/approval-review")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/reject")]
    public async Task ApproveProposal_ChangeNotShownInFull_IsRefusedAndCanBeRejected(string body, string? operationId)
    {
        var proposal = await SeedProposalAsync(executionPayload: SettingsPayload(body), operationId: operationId);
        using var human = await SignInAsync();

        using var detail = await human.Client.GetAsync($"/api/v1/admin/proposals/{proposal.ProposalId}");
        using var review = await human.Client.GetAsync($"/api/v1/admin/proposals/{proposal.ProposalId}/approval-review");
        using var approval = await human.Client.PostAsync($"/api/v1/admin/proposals/{proposal.ProposalId}/approve", null);

        (await detail.Content.ReadAsStringAsync()).Should().Contain("This proposal cannot be approved");
        review.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await review.Content.ReadAsStringAsync()).Should().Contain("This proposal cannot be approved");
        approval.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await approval.Content.ReadAsStringAsync()).Should().Contain("This proposal cannot be approved");
        _executor.ExecutionCount.Should().Be(0);
        using var rejection = await human.Client.PostAsJsonAsync($"/api/v1/admin/proposals/{proposal.ProposalId}/reject", new { reason = "Not shown in full" });
        rejection.StatusCode.Should().Be(HttpStatusCode.OK, await rejection.Content.ReadAsStringAsync());
        (await _proposalStore.GetAsync(proposal.ProposalId))!.Status.Should().Be(OperationProposalStatus.Rejected);
    }

    [IntegrationTheory]
    [InlineData("secretKey", "c2VjcmV0")]
    [InlineData("MINIO_SECRET_KEY", "c2VjcmV0")]
    [InlineData("privateKeyPem", "c2VjcmV0")]
    [InlineData("apiKeyV2", "c2VjcmV0")]
    [InlineData("passphrase", "green c2VjcmV0 river")]
    [InlineData("title", "Password = c2VjcmV0")]
    [InlineData("title", "postgres://reader:c2VjcmV0#2026@db.example/parcels")]
    [InlineData("title", "https://tiles.example/1.png?key=c2VjcmV0")]
    [InlineData("title", "https://tiles.example/1.png?subscription-key=c2VjcmV0&size=2")]
    [InlineData("title", "Bearer c2VjcmV0")]
    [InlineData("title", "eyJhbGciOiJub25lIn0.c2VjcmV0.c2ln")]
    [InlineData("title", "-----BEGIN PRIVATE KEY-----\nc2VjcmV0\n-----END PRIVATE KEY-----")]
    [Endpoint("GET /api/v1/admin/proposals")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task GetProposal_CredentialInAnyPart_IsReplacedInTheWholeAnswer(string name, string value)
    {
        var proposal = await SeedPlanAsync(new OperationProposalPlan
        {
            Summary = $"{name}={value}",
            Diff = [$"param.{name}: {value}"],
            DryRun = [$"{name}: {value}"],
            Warnings = [$"{name}={value}"],
            BlockingReasons = [$"{name}={value}"],
            ExecutionPayload = JsonSerializer.Serialize(new Dictionary<string, string> { [name] = value }),
        });
        using var human = await SignInAsync();

        (await human.Client.GetStringAsync($"/api/v1/admin/proposals/{proposal.ProposalId}")).Should().NotContain("c2VjcmV0");
        (await human.Client.GetStringAsync("/api/v1/admin/proposals")).Should().NotContain("c2VjcmV0");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}/approval-review")]
    public async Task OpenApprovalReview_CredentialInAStoredPlan_CountsItOnce()
    {
        const string address = "postgres://reader:c2VjcmV0@db.example/parcels";
        var proposal = await SeedPlanAsync(new OperationProposalPlan
        {
            Summary = $"Use {address}",
            Diff = [$"param.DATABASE_URL: {address}"],
            ExecutionPayload = JsonSerializer.Serialize(new { DATABASE_URL = address }),
        });
        using var human = await SignInAsync();

        using var review = await human.Client.GetAsync($"/api/v1/admin/proposals/{proposal.ProposalId}/approval-review");

        review.StatusCode.Should().Be(HttpStatusCode.OK);
        (await review.Content.ReadAsStringAsync()).Should().NotContain("c2VjcmV0")
            .And.Contain("1 credential value is replaced with [REDACTED].");
    }

    [IntegrationTheory]
    [InlineData("admin.connections.tables.delete", "table")]
    [InlineData("admin.import.upload-object", "key")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task GetProposal_NameOfTheTarget_IsShown(string operationId, string name)
    {
        const string target = "parcels_import_7c9e6679742540de944be07fc1f90ae7";
        var proposal = await SeedProposalAsync(
            executionPayload: JsonSerializer.Serialize(new Dictionary<string, string> { [name] = target }), operationId: operationId);
        using var human = await SignInAsync();

        (await human.Client.GetStringAsync($"/api/v1/admin/proposals/{proposal.ProposalId}")).Should().Contain(target);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task GetProposal_CharacterWithoutAShape_IsWrittenAsItsCode()
    {
        var proposal = await SeedPlanAsync(new OperationProposalPlan
        {
            Summary = "Sites \u202E",
            Diff = ["param.title: Sites \u2066"],
            ExecutionPayload = JsonSerializer.Serialize(new { title = "Sites \u200B" }),
        });
        using var human = await SignInAsync();

        using var detail = JsonDocument.Parse(await human.Client.GetStringAsync($"/api/v1/admin/proposals/{proposal.ProposalId}"));

        detail.RootElement.GetProperty("summary").GetString().Should().Be(@"Sites \u202E");
        detail.RootElement.GetProperty("diff")[0].GetString().Should().Be(@"param.title: Sites \u2066");
        detail.RootElement.GetProperty("executionPayload").GetString().Should().Be("""{"title":"Sites \u200B"}""");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}/approval-review")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/reject")]
    public async Task ApproveProposal_LongTextNotShownInFull_AnswersInTime()
    {
        var label = $"token=a;{new string(' ', 100_000)}size";
        var answers = ApproveProposal_ChangeNotShownInFull_IsRefusedAndCanBeRejected(JsonSerializer.Serialize(new { label }), "admin.layer.popup-info.set");

        await answers.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task<OperationProposal> SeedPlanAsync(OperationProposalPlan plan)
    {
        var seeded = await SeedProposalAsync(operationId: "admin.layer.popup-info.set");
        var proposal = Infrastructure.ControlPlane.CanonicalOperationGatewayTestComposition.WithVersionedInitiation(seeded with
        {
            ProposalId = $"proposal-{Guid.NewGuid():N}",
            Plan = plan,
            SealedPlanHash = Honua.Server.Features.Operations.OperationApprovalPlanSeal.Compute(plan),
        });
        (await _proposalStore.TryCreateAsync(proposal)).Should().BeTrue();
        return proposal;
    }

    private async Task<(string Shown, string?[] Warnings)> ReviewAndApproveAsync(string payload)
    {
        var proposal = await SeedProposalAsync(executionPayload: payload);
        using var human = await SignInAsync();
        using var detail = await human.Client.GetAsync($"/api/v1/admin/proposals/{proposal.ProposalId}");
        using var response = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());

        using var approval = await human.ApproveAsync(proposal.ProposalId);

        approval.StatusCode.Should().Be(HttpStatusCode.OK, await approval.Content.ReadAsStringAsync());
        _executor.ExecutionCount.Should().Be(1);
        return (response.RootElement.GetProperty("executionPayload").GetString()!,
            [.. response.RootElement.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())]);
    }

    private static string SettingsPayload(string body)
        => JsonSerializer.Serialize(new { operationId = "admin.layer.drawing-info.set", parameters = new { storageLayerId = "7", body } });
}
