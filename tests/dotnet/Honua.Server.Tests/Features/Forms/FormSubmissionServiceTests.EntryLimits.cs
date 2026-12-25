// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.Server.Features.Forms;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormSubmissionServiceTests
{
    // Allows for the copies of the text made while it is read.
    private const int TextAllocationFactor = 12;

    [UnitTest]
    public async Task SubmitAsync_UnknownForm_Returns404WithoutReadingTheBody()
    {
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Create]) { HasReleasedVersion = false };

        var submission = await SubmitUnreadAsync(store, role: "data-editor");

        submission.Should().Be((StatusCodes.Status404NotFound, false));
    }

    [UnitTest]
    public async Task SubmitAsync_CallerWithoutEditRights_Returns403WithoutReadingTheBody()
    {
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Create]);

        var submission = await SubmitUnreadAsync(store, role: "reader");

        submission.Should().Be((StatusCodes.Status403Forbidden, false));
    }

    [UnitTheory]
    [InlineData("attachments", FormSubmissionEntryLimits.MaxAttachments)]
    [InlineData("values", FormSubmissionEntryLimits.MaxAnswers)]
    [InlineData("repeatRowIds", FormSubmissionEntryLimits.MaxRepeatRows)]
    public async Task SubmitAsync_ListBeyondItsLimit_Returns400NamingTheLimit(string list, int limit)
    {
        var (status, body) = await SubmitTextAsync(SubmissionWith(list, limit + 1));

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain($"'{list}' has too many entries. Maximum per submission: {limit}.".Replace("'", "\\u0027", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData("attachments")]
    [InlineData("values")]
    [InlineData("repeatRowIds")]
    public void FindError_ListFarBeyondItsLimit_CountsWithoutCreatingEntries(string list)
    {
        var submission = Encoding.UTF8.GetBytes(SubmissionWith(list, 1_000_000));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = FormSubmissionEntryLimits.FindError(submission);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        error.Should().StartWith($"'{list}' has too many entries.");
        allocated.Should().BeLessThan(64 * 1024);
    }

    [UnitTheory]
    [InlineData("attachments")]
    [InlineData("values")]
    [InlineData("repeatRowIds")]
    public async Task SubmitAsync_ListFarBeyondItsLimit_AllocatesOnlyTheText(string list)
    {
        var submission = SubmissionWith(list, 100_000);
        _ = await SubmitTextAsync("{}");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var (status, _) = await SubmitTextAsync(submission);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        status.Should().Be(StatusCodes.Status400BadRequest);
        allocated.Should().BeLessThan((long)submission.Length * TextAllocationFactor);
    }

    [UnitTheory]
    [InlineData("attachments", FormSubmissionEntryLimits.MaxAttachments)]
    [InlineData("values", FormSubmissionEntryLimits.MaxAnswers)]
    [InlineData("repeatRowIds", FormSubmissionEntryLimits.MaxRepeatRows)]
    public void FindError_ListAtItsLimit_IsAccepted(string list, int limit)
        => FormSubmissionEntryLimits.FindError(Encoding.UTF8.GetBytes(SubmissionWith(list, limit))).Should().BeNull();

    [UnitTest]
    public void FindError_ListSplitOverRepeatedProperties_CountsTogether()
    {
        const string half = "[{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{}]";

        FormSubmissionEntryLimits.FindError(Encoding.UTF8.GetBytes($$"""{"attachments":{{half}},"attachments":{{half}}}"""))
            .Should().StartWith("'attachments' has too many entries.");
    }

    [UnitTest]
    public void FindError_LongAnswersAndGeometry_AreNotCountedAsEntries()
    {
        var numbers = string.Join(',', Enumerable.Range(0, 50_000));

        FormSubmissionEntryLimits.FindError(Encoding.UTF8.GetBytes(
                $$$"""{"geometry":{"coordinates":[{{{numbers}}}]},"values":{"track":[{{{numbers}}}]},"attachments":[{"fieldId":"photo"}]}"""))
            .Should().BeNull();
    }

    [UnitTest]
    public async Task SubmitAsync_EditRightsOnAnEarlierReleasedVersion_ReadsTheSubmission()
    {
        var earlier = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Create]).PackageVersion;
        var store = new FakeFormPackageStore(WithUnknownTarget(earlier)) { Versions = [earlier] };

        var (_, bodyWasRead) = await SubmitUnreadAsync(store, role: "data-editor");

        bodyWasRead.Should().BeTrue();
    }

    private static FormPackageVersion WithUnknownTarget(FormPackageVersion version)
        => new()
        {
            FormId = version.FormId,
            Version = version.Version + 1,
            Status = version.Status,
            Package = new FormPackageDocument { Target = new FormTargetDefinition { ServiceId = "elsewhere", LayerId = 9 } },
        };

    private static string SubmissionWith(string list, int count)
        => list switch
        {
            "attachments" => $$"""{"attachments":[{{string.Join(',', Enumerable.Repeat("{}", count))}}]}""",
            "values" => $$$"""{"values":{{{{string.Join(',', Enumerable.Range(0, count).Select(static key => $"\"{key}\":1"))}}}}}""",
            _ => $$$"""{"repeatRowIds":{"trees":[{{{string.Join(',', Enumerable.Repeat("\"1\"", count - 1))}}}]}}""",
        };

    private static async Task<(int Status, string Body)> SubmitTextAsync(string submission)
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Create]);
        var context = CreateJsonContext(submission, requestServices);

        var result = await CreateService(store, new FakeFeatureWriter()).SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static async Task<(int Status, bool BodyWasRead)> SubmitUnreadAsync(FakeFormPackageStore store, string role)
    {
        using var requestServices = CreateRequestServices();
        var context = CreateJsonContext("""{"values":{"name":"Oak"}}""", requestServices);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "field-user"), new Claim("roles", role)], "test"));
        var body = context.Request.Body;

        var result = await CreateService(store, new FakeFeatureWriter()).SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        return (context.Response.StatusCode, !body.CanRead || body.Position > 0);
    }
}
