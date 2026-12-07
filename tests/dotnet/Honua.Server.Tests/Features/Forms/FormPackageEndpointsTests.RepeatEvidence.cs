// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.FieldWorkflows.Review;
using Honua.Core.Features.Forms.Packages;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormPackageEndpointsTests
{
    private static readonly byte[] _repeatPhotoRowOne = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=");

    private static readonly byte[] _repeatPhotoRowTwo = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    [Endpoint("GET /api/v1/admin/field-workflows/submissions/{submissionId}")]
    public async Task SubmitForm_WithTwoRepeatRowsAndDistinctPhotos_PersistsReplaysAndRetrievesExactHashes()
    {
        var published = await PublishPackageAsync(CreateRepeatEvidencePackage());
        var rowIds = (Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        var hashes = (Convert.ToHexStringLower(SHA256.HashData(_repeatPhotoRowOne)), Convert.ToHexStringLower(SHA256.HashData(_repeatPhotoRowTwo)));

        await AssertChecksumRejectionPreservesRepeatRowAsync(published.FormId, rowIds, hashes.Item2);

        var corrected = CreateRepeatEvidenceSubmission($"repeat-accept-{Guid.NewGuid():N}", rowIds, hashes);
        using var acceptedResponse = await PostRepeatMultipartAsync(published.FormId, corrected);
        acceptedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var accepted = await ReadJsonAsync(acceptedResponse, FormPackageJsonContext.Default.FormSubmissionResponse);

        try
        {
            await AssertRepeatSubmissionAcceptedAndReplayedAsync((published.FormId, corrected), accepted, rowIds);
            await AssertRepeatSubmissionReadbackAsync(accepted, rowIds, hashes);
        }
        finally
        {
            await CleanupAcceptedAttachmentsAsync(accepted);
        }
    }

    private async Task AssertChecksumRejectionPreservesRepeatRowAsync(
        string formId,
        (string RowOneId, string RowTwoId) rowIds,
        string validSecondHash)
    {
        var rejectedSubmission = CreateRepeatEvidenceSubmission(
            $"repeat-reject-{Guid.NewGuid():N}",
            rowIds,
            (new string('f', 64), validSecondHash));
        using var rejectedResponse = await PostRepeatMultipartAsync(formId, rejectedSubmission);
        rejectedResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var rejectedBody = await ReadJsonAsync(rejectedResponse, FormPackageJsonContext.Default.FormSubmissionResponse);
        rejectedBody.Status.Should().Be("rejected");
        rejectedBody.ValidationIssues.Should().Contain(issue => issue.Code == "attachmentChecksumMismatch");
        rejectedBody.AttachmentOutcomes.Should().ContainSingle(outcome =>
            outcome.RepeatFieldId == "defects" && outcome.RepeatRowId == rowIds.RowOneId && outcome.Status == "rejected");
    }

    private async Task AssertRepeatSubmissionAcceptedAndReplayedAsync(
        (string FormId, FormSubmissionRequest Submission) request,
        FormSubmissionResponse accepted,
        (string RowOneId, string RowTwoId) rowIds)
    {
        accepted.Status.Should().Be("accepted");
        accepted.TargetFeatureId.Should().NotBeNull();
        accepted.RepeatRowIds.Should().ContainKey("defects");
        accepted.RepeatRowIds!["defects"].Should().Equal(rowIds.RowOneId, rowIds.RowTwoId);
        accepted.AttachmentOutcomes.Should().HaveCount(2);

        using var replayResponse = await PostRepeatMultipartAsync(request.FormId, request.Submission);
        replayResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var replayed = await ReadJsonAsync(replayResponse, FormPackageJsonContext.Default.FormSubmissionResponse);
        replayed.IdempotentReplay.Should().BeTrue();
        replayed.SubmissionId.Should().Be(accepted.SubmissionId);
        replayed.RepeatRowIds!["defects"].Should().Equal(rowIds.RowOneId, rowIds.RowTwoId);
        replayed.AttachmentOutcomes.Should().BeEquivalentTo(accepted.AttachmentOutcomes);
    }

    private async Task AssertRepeatSubmissionReadbackAsync(
        FormSubmissionResponse accepted,
        (string RowOneId, string RowTwoId) rowIds,
        (string HashOne, string HashTwo) hashes)
    {
        var rowOneOutcome = accepted.AttachmentOutcomes.Single(o => o.RepeatRowId == rowIds.RowOneId);
        var rowTwoOutcome = accepted.AttachmentOutcomes.Single(o => o.RepeatRowId == rowIds.RowTwoId);
        rowOneOutcome.Sha256.Should().Be(hashes.HashOne);
        rowTwoOutcome.Sha256.Should().Be(hashes.HashTwo);
        await AssertAttachmentDownloadAsync(accepted.TargetFeatureId!.Value, rowOneOutcome.AttachmentId!.Value, _repeatPhotoRowOne);
        await AssertAttachmentDownloadAsync(accepted.TargetFeatureId!.Value, rowTwoOutcome.AttachmentId!.Value, _repeatPhotoRowTwo);

        var detail = await GetJsonAsync(
            $"/api/v1/admin/field-workflows/submissions/{accepted.SubmissionId}",
            FieldReviewJsonContext.Default.FieldSubmissionDetail);
        detail.Record.RepeatRowIds.Should().ContainKey("defects");
        detail.Record.RepeatRowIds!["defects"].Should().Equal(rowIds.RowOneId, rowIds.RowTwoId);
        detail.Attachments.Should().HaveCount(2);
        detail.Attachments.Should().ContainSingle(a =>
            a.AttachmentId == rowOneOutcome.AttachmentId && a.ClientAttachmentId == "att-row-1" &&
            a.FieldId == "defect_photo" && a.RepeatFieldId == "defects" &&
            a.RepeatRowId == rowIds.RowOneId && a.Sha256 == hashes.HashOne);
        detail.Attachments.Should().ContainSingle(a =>
            a.AttachmentId == rowTwoOutcome.AttachmentId && a.ClientAttachmentId == "att-row-2" &&
            a.FieldId == "defect_photo" && a.RepeatFieldId == "defects" &&
            a.RepeatRowId == rowIds.RowTwoId && a.Sha256 == hashes.HashTwo);
    }

    private async Task<HttpResponseMessage> PostRepeatMultipartAsync(string formId, FormSubmissionRequest submission)
    {
        using var form = new MultipartFormDataContent();
        using var submissionPart = new StringContent(
            JsonSerializer.Serialize(submission, FormPackageJsonContext.Default.FormSubmissionRequest),
            Encoding.UTF8,
            "application/json");
        form.Add(submissionPart, "submission");

        using var fileOne = new ByteArrayContent(_repeatPhotoRowOne);
        fileOne.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(fileOne, "file0", "row1.png");

        using var fileTwo = new ByteArrayContent(_repeatPhotoRowTwo);
        fileTwo.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(fileTwo, "file1", "row2.png");

        return await _fixture.Client.PostAsync($"/api/v1/forms/{formId}/submissions", form);
    }

    private async Task AssertAttachmentDownloadAsync(long featureId, long attachmentId, byte[] expectedBytes)
    {
        using var download = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{featureId}/attachments/{attachmentId}");
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        var actualBytes = await download.Content.ReadAsByteArrayAsync();
        actualBytes.Should().Equal(expectedBytes);
        Convert.ToHexStringLower(SHA256.HashData(actualBytes))
            .Should().Be(Convert.ToHexStringLower(SHA256.HashData(expectedBytes)));
    }

    private async Task CleanupAcceptedAttachmentsAsync(FormSubmissionResponse accepted)
    {
        if (accepted.TargetFeatureId is not > 0)
        {
            return;
        }

        using var scope = _fixture.Services.CreateScope();
        var attachmentStore = scope.ServiceProvider.GetRequiredService<IAttachmentStore>();
        foreach (var outcome in accepted.AttachmentOutcomes.Where(o => o.Status == "accepted" && o.AttachmentId is > 0))
        {
            await attachmentStore.DeleteAsync(
                WebAppFixture.TestLayerId,
                accepted.TargetFeatureId.Value,
                outcome.AttachmentId!.Value);
        }
    }

    private static FormPackageDocument CreateRepeatEvidencePackage()
        => new()
        {
            FormId = $"repeat-evidence-{Guid.NewGuid():N}",
            Title = "Repeat Evidence Inspection",
            Target = new FormTargetDefinition { ServiceId = WebAppFixture.TestServiceId, LayerId = WebAppFixture.TestLayerId },
            Sections =
            [
                new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name"] },
                new FormSectionDefinition { SectionId = "defects", Label = "Defects", Repeatable = true, MinInstances = 1, MaxInstances = 5, FieldIds = ["defect_photo"] }
            ],
            Fields =
            [
                new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" },
                new FormFieldDefinition { FieldId = "defect_photo", Label = "Defect Photo", Type = "attachment", SectionId = "defects" }
            ],
            SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create], RequiresGeometry = true, AllowAttachments = true },
            AttachmentPolicy = CreateRepeatEvidenceAttachmentPolicy()
        };

    private static FormAttachmentPolicy CreateRepeatEvidenceAttachmentPolicy()
        => new()
        {
            Enabled = true,
            MaxAttachmentsPerSubmission = 10,
            MaxAttachmentBytes = 1_000_000,
            MaxTotalBytes = 5_000_000,
            AllowedContentTypes = ["image/png"],
            Fields = [new FormFieldAttachmentPolicy { FieldId = "defect_photo", MaxCount = 1, AllowedContentTypes = ["image/png"] }]
        };

    private static FormSubmissionRequest CreateRepeatEvidenceSubmission(
        string idempotencyKey,
        (string RowOneId, string RowTwoId) rowIds,
        (string HashOne, string HashTwo) hashes)
        => new()
        {
            IdempotencyKey = idempotencyKey,
            FormVersion = 1,
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = JsonElement.Parse("\"Bridge 7 Inspection\"") },
            Geometry = JsonElement.Parse("""{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["defects"] = [rowIds.RowOneId, rowIds.RowTwoId] },
            Attachments =
            [
                CreateRepeatEvidenceDescriptor(("att-row-1", rowIds.RowOneId), ("file0", "row1.png"), (_repeatPhotoRowOne.Length, hashes.HashOne)),
                CreateRepeatEvidenceDescriptor(("att-row-2", rowIds.RowTwoId), ("file1", "row2.png"), (_repeatPhotoRowTwo.Length, hashes.HashTwo))
            ]
        };

    private static FormSubmissionAttachmentDescriptor CreateRepeatEvidenceDescriptor(
        (string ClientId, string RowId) identity,
        (string PartName, string FileName) part,
        (long SizeBytes, string Sha256) digest)
        => new()
        {
            ClientAttachmentId = identity.ClientId,
            FieldId = "defect_photo",
            RepeatFieldId = "defects",
            RepeatRowId = identity.RowId,
            PartName = part.PartName,
            Filename = part.FileName,
            ContentType = "image/png",
            SizeBytes = digest.SizeBytes,
            Sha256 = digest.Sha256
        };
}
