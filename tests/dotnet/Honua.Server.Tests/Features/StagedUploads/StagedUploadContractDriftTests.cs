// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.StagedUploads;

// The fixtures are the documents external clients parse. A change here is a contract change.
[Collection("Unit")]
public sealed class StagedUploadContractDriftTests
{
    private static readonly StagedUploadPart _part = new()
    {
        Number = 1,
        SizeBytes = 8,
        Sha256 = new byte[32],
        StorageKey = "part-1.private",
    };

    private static readonly StagedUploadSession _uploading = new()
    {
        SessionId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
        Request = new StagedUploadRequest
        {
            OwnerId = "owner-fingerprint",
            IdempotencyKey = "private-key",
            FileName = "terrain.las",
            MediaType = "application/octet-stream",
            SizeBytes = 20,
            Sha256 = new byte[32],
        },
        PartSizeBytes = 8,
        State = StagedUploadState.Uploading,
        CreatedAt = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero),
        ExpiresAt = new DateTimeOffset(2027, 1, 3, 3, 4, 5, TimeSpan.Zero),
        Parts = [_part],
    };

    private static readonly StagedUploadSession _completed = _uploading with
    {
        State = StagedUploadState.Completed,
        CompletedAt = new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero),
        ContentKey = "content.private",
    };

    [UnitTest]
    public void UploadSession_Uploading_MatchesTheContractFixture() => ShouldMatch(
        "upload-session-uploading.v1.json",
        JsonSerializer.Serialize(UploadSessionResponse.From(_uploading), StagedUploadJsonContext.Default.UploadSessionResponse));

    [UnitTest]
    public void UploadSession_Completed_MatchesTheContractFixture() => ShouldMatch(
        "upload-session-completed.v1.json",
        JsonSerializer.Serialize(UploadSessionResponse.From(_completed), StagedUploadJsonContext.Default.UploadSessionResponse));

    [UnitTest]
    public void UploadSession_Aborted_MatchesTheContractFixture() => ShouldMatch(
        "upload-session-aborted.v1.json",
        JsonSerializer.Serialize(
            UploadSessionResponse.From(_uploading with { State = StagedUploadState.Aborted }), StagedUploadJsonContext.Default.UploadSessionResponse));

    [UnitTest]
    public void UploadSession_Expired_MatchesTheContractFixture() => ShouldMatch(
        "upload-session-expired.v1.json",
        JsonSerializer.Serialize(
            UploadSessionResponse.From(_uploading with { State = StagedUploadState.Expired }), StagedUploadJsonContext.Default.UploadSessionResponse));

    [UnitTest]
    public async Task EveryFailure_WritesTheProblemDocumentInTheContractFixture()
    {
        var problems = new JsonArray();
        foreach (var failure in Enum.GetValues<StagedUploadFailure>().OrderBy(value => StagedUploadProblems.Describe(value).Code, StringComparer.Ordinal))
        {
            problems.Add(await WriteProblemAsync(failure));
        }

        ShouldMatch("upload-errors.v1.json", new JsonObject { ["contractVersion"] = 1, ["errors"] = problems }.ToJsonString());
    }

    [UnitTest]
    public void UploadPart_MatchesTheContractFixture() => ShouldMatch(
        "upload-part.v1.json",
        JsonSerializer.Serialize(UploadPartResponse.From(_part), StagedUploadJsonContext.Default.UploadPartResponse));

    [UnitTest]
    public void StagedArtifactReference_MatchesTheContractFixtureAndParsesBack()
    {
        var reference = StagedArtifactReference.For(_completed);

        ShouldMatch(
            "staged-artifact-reference.v1.json",
            JsonSerializer.Serialize(reference, StagedUploadJsonContext.Default.StagedArtifactReference));
        StagedArtifactReference.TryParseSessionId(reference.Reference, out var sessionId).Should().BeTrue();
        sessionId.Should().Be(_completed.SessionId);
    }

    [UnitTest]
    public void DeclaredSchemaVersion_MatchesTheServedReference()
        => ComponentVersionsDeclaration.Embedded.SchemaVersions["staged-artifact-reference"]
            .Should().Be(StagedArtifactReference.CurrentContractVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));

    [UnitTest]
    public void EveryFailure_HasItsOwnStableCode()
    {
        var codes = Enum.GetValues<StagedUploadFailure>().Select(failure => StagedUploadProblems.Describe(failure).Code).ToList();

        codes.Should().OnlyHaveUniqueItems().And.OnlyContain(code => code.StartsWith("upload."));
    }

    [UnitTest]
    public void InsufficientStorage_IsA507TheClientDoesNotRetry()
    {
        var context = new DefaultHttpContext();

        StagedUploadProblems.From(context, StagedUploadException.InsufficientStorage());

        StagedUploadProblems.Describe(StagedUploadFailure.InsufficientStorage)
            .Should().Be((StatusCodes.Status507InsufficientStorage, "Insufficient upload storage", "upload.insufficient_storage"));
        context.Response.Headers.RetryAfter.Should().BeEmpty();
    }

    // The document is the one written to the client, without the members that differ per request.
    private static async Task<JsonNode> WriteProblemAsync(StagedUploadFailure failure)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await StagedUploadProblems.From(context, new StagedUploadException(failure, "detail")).ExecuteAsync(context);
        var document = JsonNode.Parse(body.ToArray())!.AsObject();
        var problem = new JsonObject();
        foreach (var member in new[] { "code", "status", "title", "retryable", "retryAfterSeconds" })
        {
            if (document[member] is { } value)
            {
                problem[member] = value.DeepClone();
            }
        }

        context.Response.Headers.RetryAfter.ToString().Should().Be(document["retryAfterSeconds"]?.ToString() ?? string.Empty);
        return problem;
    }

    private static void ShouldMatch(string fixture, string actual)
    {
        var expected = File.ReadAllText(RepositoryPaths.Resolve("tests", "fixtures", "staged-uploads", "contracts", fixture));
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).Should().BeTrue(actual);
    }
}
