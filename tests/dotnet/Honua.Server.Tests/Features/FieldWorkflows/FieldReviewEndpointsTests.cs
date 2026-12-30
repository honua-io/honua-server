// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FieldWorkflows.Review;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.FieldWorkflows;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class FieldReviewEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions")]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions/{submissionId}")]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/assignment")]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/decision")]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/comments")]
    public async Task ReviewWorkflow_ListAssignCommentApprove_TransitionsAndAudits()
    {
        var submissionId = await SeedSubmissionAsync("review-flow-1", "Inspection A");

        // List surfaces the submitted record with default pending review state and
        // mobile-consumable metadata (sync status, device id, submitter hash).
        var list = await GetJsonAsync(
            "/api/v1/admin/field-workflows/submissions",
            FieldReviewJsonContext.Default.FieldSubmissionListResult);
        list.Total.Should().BeGreaterThanOrEqualTo(1);
        var listed = list.Items.Should().ContainSingle(item => item.SubmissionId == submissionId).Subject;
        listed.Review.Status.Should().Be(FieldReviewStatus.Pending);
        listed.SyncStatus.Should().Be(FieldSyncStatus.Synced);
        listed.DeviceId.Should().Be("field-client-1");
        listed.SubmitterHash.Should().NotBeNullOrEmpty();

        // Detail returns review state, comments, and attachment metadata.
        var detail = await GetJsonAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}",
            FieldReviewJsonContext.Default.FieldSubmissionDetail);
        detail.Record.SubmissionId.Should().Be(submissionId);
        detail.Comments.Should().BeEmpty();

        // Assignment moves a pending record to in_review.
        var assigned = await PostJsonAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}/assignment",
            new FieldReviewAssignmentRequest { AssignedTo = "reviewer-1" },
            FieldReviewJsonContext.Default.FieldReviewAssignmentRequest,
            FieldReviewJsonContext.Default.FieldReviewState);
        assigned.Status.Should().Be(FieldReviewStatus.InReview);
        assigned.AssignedTo.Should().Be("reviewer-1");

        // A correction-request comment transitions to changes_requested.
        var commentResponse = await _fixture.Client.PostAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}/comments",
            JsonContent(new FieldReviewCommentRequest { Body = "Please retake the photo.", CorrectionRequest = true },
                FieldReviewJsonContext.Default.FieldReviewCommentRequest));
        commentResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var afterComment = await GetJsonAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}",
            FieldReviewJsonContext.Default.FieldSubmissionDetail);
        afterComment.Record.Review.Status.Should().Be(FieldReviewStatus.ChangesRequested);
        afterComment.Comments.Should().ContainSingle(c => c.CorrectionRequest && c.Body == "Please retake the photo.");

        // Approve records a decision and audits it.
        var approved = await PostJsonAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}/decision",
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Approved, Note = "Looks good." },
            FieldReviewJsonContext.Default.FieldReviewDecisionRequest,
            FieldReviewJsonContext.Default.FieldReviewState);
        approved.Status.Should().Be(FieldReviewStatus.Approved);
        approved.DecidedBy.Should().NotBeNullOrEmpty();
        approved.DecidedAt.Should().NotBeNull();

        // The approval decision is recorded in the append-only audit log.
        var auditCount = await CountAuditAsync(submissionId, "field.review.decision.approved");
        auditCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions")]
    public async Task List_WithReviewStatusFilter_ReturnsOnlyMatching()
    {
        var pending = await SeedSubmissionAsync("filter-pending", "Pending record");
        var rejected = await SeedSubmissionAsync("filter-rejected", "Rejected record");

        var rejectResponse = await _fixture.Client.PostAsync(
            $"/api/v1/admin/field-workflows/submissions/{rejected}/decision",
            JsonContent(new FieldReviewDecisionRequest { Status = FieldReviewStatus.Rejected },
                FieldReviewJsonContext.Default.FieldReviewDecisionRequest));
        rejectResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var rejectedList = await GetJsonAsync(
            $"/api/v1/admin/field-workflows/submissions?reviewStatus={FieldReviewStatus.Rejected}",
            FieldReviewJsonContext.Default.FieldSubmissionListResult);
        rejectedList.Items.Should().Contain(item => item.SubmissionId == rejected);
        rejectedList.Items.Should().NotContain(item => item.SubmissionId == pending);
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/decision")]
    public async Task Decide_WithInvalidStatus_Returns400()
    {
        var submissionId = await SeedSubmissionAsync("invalid-status", "Record");
        var response = await _fixture.Client.PostAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}/decision",
            JsonContent(new FieldReviewDecisionRequest { Status = "pending" },
                FieldReviewJsonContext.Default.FieldReviewDecisionRequest));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions/{submissionId}")]
    public async Task Get_UnknownSubmission_Returns404()
    {
        var response = await _fixture.Client.GetAsync(
            $"/api/v1/admin/field-workflows/submissions/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/decision")]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions/{submissionId}")]
    public async Task Decide_TwoReviewersOnUnreviewedSubmission_SecondReturns409AndPreservesFirst()
    {
        var submissionId = await SeedSubmissionAsync("unreviewed-conflict", "Record");
        var path = $"/api/v1/admin/field-workflows/submissions/{submissionId}/decision";

        using var firstContent = JsonContent(
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Approved, Note = "First decision" },
            FieldReviewJsonContext.Default.FieldReviewDecisionRequest);
        using var firstResponse = await _fixture.Client.PostAsync(path, firstContent);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstState = await ReadJsonAsync(firstResponse, FieldReviewJsonContext.Default.FieldReviewState);

        using var secondContent = JsonContent(
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Rejected, Note = "Second decision" },
            FieldReviewJsonContext.Default.FieldReviewDecisionRequest);
        using var secondResponse = await _fixture.Client.PostAsync(path, secondContent);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await secondResponse.Content.ReadAsStringAsync()).Should().Contain("If-Match");

        var detail = await GetJsonAsync(
            $"/api/v1/admin/field-workflows/submissions/{submissionId}",
            FieldReviewJsonContext.Default.FieldSubmissionDetail);
        detail.Record.Review.Status.Should().Be(FieldReviewStatus.Approved);
        detail.Record.Review.DecisionNote.Should().Be("First decision");
        detail.Record.Review.ETag.Should().Be(firstState.ETag);
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/decision")]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions/{submissionId}")]
    public async Task Decide_ConcurrentReviewersOnUnreviewedSubmission_ExactlyOneSucceeds()
    {
        var submissionId = await SeedSubmissionAsync("unreviewed-race", "Record");
        var path = $"/api/v1/admin/field-workflows/submissions/{submissionId}/decision";

        using var approveContent = JsonContent(
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Approved, Note = "Approve" },
            FieldReviewJsonContext.Default.FieldReviewDecisionRequest);
        using var rejectContent = JsonContent(
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Rejected, Note = "Reject" },
            FieldReviewJsonContext.Default.FieldReviewDecisionRequest);
        var responses = await Task.WhenAll(
            _fixture.Client.PostAsync(path, approveContent),
            _fixture.Client.PostAsync(path, rejectContent));
        try
        {
            responses.Select(static r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
            var winner = await ReadJsonAsync(
                responses.Single(static r => r.StatusCode == HttpStatusCode.OK),
                FieldReviewJsonContext.Default.FieldReviewState);

            var detail = await GetJsonAsync(
                $"/api/v1/admin/field-workflows/submissions/{submissionId}",
                FieldReviewJsonContext.Default.FieldSubmissionDetail);
            detail.Record.Review.Status.Should().Be(winner.Status);
            detail.Record.Review.ETag.Should().Be(winner.ETag);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("POST /api/v1/admin/field-workflows/submissions/{submissionId}/decision")]
    public async Task Decide_WithMatchingIfMatch_UpdatesExistingDecisionAndRejectsStaleETag()
    {
        var submissionId = await SeedSubmissionAsync("if-match-valid", "Record");
        var path = $"/api/v1/admin/field-workflows/submissions/{submissionId}/decision";

        var first = await PostJsonAsync(
            path,
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Approved, Note = "Initial" },
            FieldReviewJsonContext.Default.FieldReviewDecisionRequest,
            FieldReviewJsonContext.Default.FieldReviewState);

        using var updateResponse = await SendDecisionWithIfMatchAsync(
            path,
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Rejected, Note = "Revised" },
            first.ETag);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var revised = await ReadJsonAsync(updateResponse, FieldReviewJsonContext.Default.FieldReviewState);
        revised.Status.Should().Be(FieldReviewStatus.Rejected);
        revised.ETag.Should().NotBe(first.ETag);

        using var staleResponse = await SendDecisionWithIfMatchAsync(
            path,
            new FieldReviewDecisionRequest { Status = FieldReviewStatus.Approved },
            first.ETag);
        staleResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private async Task<HttpResponseMessage> SendDecisionWithIfMatchAsync(
        string path,
        FieldReviewDecisionRequest decision,
        string etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent(decision, FieldReviewJsonContext.Default.FieldReviewDecisionRequest)
        };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await _fixture.Client.SendAsync(request);
    }

    private Task<Guid> SeedSubmissionAsync(string suffix, string name)
        => new FieldWorkflowSubmissionSeed(_fixture.Services, "Field review").SeedSubmissionAsync(suffix, name);

    private async Task<long> CountAuditAsync(Guid submissionId, string action)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM honua.audit_log
            WHERE resource_type = 'field_submission'
              AND resource_id = @resource_id
              AND action = @action;
            """;
        command.Parameters.AddWithValue("resource_id", submissionId.ToString());
        command.Parameters.AddWithValue("action", action);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private async Task<T> GetJsonAsync<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
    {
        var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response, jsonTypeInfo);
    }

    private async Task<TResponse> PostJsonAsync<TRequest, TResponse>(
        string path,
        TRequest request,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestTypeInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseTypeInfo)
    {
        var response = await _fixture.Client.PostAsync(path, JsonContent(request, requestTypeInfo));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return await ReadJsonAsync(response, responseTypeInfo);
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var value = JsonSerializer.Deserialize(payload, jsonTypeInfo);
        value.Should().NotBeNull(payload);
        return value!;
    }

    private static StringContent JsonContent<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
        => new(JsonSerializer.Serialize(value, jsonTypeInfo), Encoding.UTF8, "application/json");
}
