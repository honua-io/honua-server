// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Forms;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class AdminPreconditionsTests
{
    [UnitTheory]
    [InlineData(null, "\"abc\"")]
    [InlineData("*", "\"abc\"")]
    [InlineData("\"abc\"", "\"abc\"")]
    [InlineData("abc", "\"abc\"")]
    [InlineData("W/\"abc\"", "\"abc\"")]
    public void ETagMatches_AcceptsEquivalentTags(string? expected, string actual)
        => AdminPreconditions.ETagMatches(expected, actual).Should().BeTrue();

    [UnitTest]
    public void ETagMatches_RejectsStaleTag()
        => AdminPreconditions.ETagMatches("\"stale\"", "\"abc\"").Should().BeFalse();

    [UnitTest]
    public void ReadIdempotencyKey_RejectsEmptyAndOversizedKeys()
    {
        var omitted = new DefaultHttpContext();
        AdminPreconditions.ReadIdempotencyKey(omitted).Should().Be(new IdempotencyKeyRead(null, null));

        var empty = new DefaultHttpContext();
        empty.Request.Headers["Idempotency-Key"] = "   ";
        AdminPreconditions.ReadIdempotencyKey(empty).Error.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var tooLong = new DefaultHttpContext();
        tooLong.Request.Headers["Idempotency-Key"] = new string('k', AdminPreconditions.MaxIdempotencyKeyLength + 1);
        AdminPreconditions.ReadIdempotencyKey(tooLong).Error.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task FormPublish_StaleIfMatch_Returns412WithoutPublishing()
    {
        var store = Substitute.For<IFormPackageStore>();
        store.GetVersionAsync("inspection", 1, Arg.Any<CancellationToken>())
            .Returns(SampleFormVersion("inspection", 1, "\"etag-current\""));
        var service = CreateFormService(store);
        var context = CreateHttpContext("POST");
        context.Request.Headers.IfMatch = "\"etag-stale\"";

        var result = await service.PublishAsync(context, "inspection", 1);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        await store.DidNotReceive().PublishAsync(Arg.Any<FormPackagePublishRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task FormCreateDraft_IdempotencyKey_ReplaysAndConflictsOnMismatch()
    {
        var store = Substitute.For<IFormPackageStore>();
        var saved = SampleFormVersion("inspection", 1, "\"etag-1\"");
        store.SaveDraftIdempotentAsync(Arg.Any<FormDraftCreateRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new FormIdempotentCreateResult(saved),
                new FormIdempotentCreateResult(null) { IsConflict = true });
        var service = CreateFormService(store);

        var replayCtx = CreateDraftContext("idem-1", "inspection");
        var first = await service.CreateDraftAsync(replayCtx);
        first.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status201Created);
        replayCtx.Response.Headers.ETag.ToString().Should().Be("\"etag-1\"");

        var conflictCtx = CreateDraftContext("idem-1", "other");
        var second = await service.CreateDraftAsync(conflictCtx);
        second.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    public async Task FormReopen_IdempotencyKey_ReplaysAndConflictsOnMismatch()
    {
        var store = Substitute.For<IFormPackageStore>();
        var draft = SampleFormVersion("inspection", 2, "\"etag-2\"");
        store.ReopenIdempotentAsync(Arg.Any<FormReopenRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new FormIdempotentCreateResult(draft),
                new FormIdempotentCreateResult(null) { IsConflict = true });
        var service = CreateFormService(store);

        var okCtx = CreateHttpContext("POST");
        okCtx.Request.Headers["Idempotency-Key"] = "reopen-1";
        var okResult = await service.ReopenAsync(okCtx, "inspection", 1);
        okResult.Should().BeAssignableTo<IValueHttpResult>().Which.Value.Should().Be(draft);
        ((okResult as IStatusCodeHttpResult)?.StatusCode ?? okCtx.Response.StatusCode)
            .Should().Be(StatusCodes.Status200OK);
        okCtx.Response.Headers.ETag.ToString().Should().Be("\"etag-2\"");

        var conflictCtx = CreateHttpContext("POST");
        conflictCtx.Request.Headers["Idempotency-Key"] = "reopen-1";
        (await service.ReopenAsync(conflictCtx, "inspection", 9)).Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    public async Task WorkflowPackage_TryUpdateWithStaleTimestamp_DoesNotOverwrite()
    {
        var store = new InMemoryWorkflowPackageStore();
        var original = SampleWorkflowPackage("pkg-1", new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        await store.TryCreatePackageAsync(original);
        var originalEtag = AdminPreconditions.ComputeWorkflowPackageETag(original);

        var updated = original with { Name = "Updated", UpdatedAt = original.UpdatedAt.AddMinutes(1) };
        var staleAttempt = await store.TryUpdatePackageAsync(new WorkflowPackageUpdateRequest
        {
            Package = updated,
            ExpectedUpdatedAt = original.UpdatedAt.AddMinutes(-5)
        });
        staleAttempt.Should().BeNull();
        (await store.GetPackageAsync("pkg-1"))!.Name.Should().Be("Original");

        var freshAttempt = await store.TryUpdatePackageAsync(new WorkflowPackageUpdateRequest
        {
            Package = updated,
            ExpectedUpdatedAt = original.UpdatedAt
        });
        freshAttempt.Should().NotBeNull();
        freshAttempt!.Name.Should().Be("Updated");
        AdminPreconditions.ComputeWorkflowPackageETag(freshAttempt).Should().NotBe(originalEtag);
    }

    [UnitTest]
    public void OpenApiSpec_DocumentsIfMatchAndIdempotencyKey()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Join(FindRepoRoot(), "docs", "developer", "api-specs", "admin-api.json")));
        var paths = doc.RootElement.GetProperty("paths");

        AssertHeaderParamAndStatus(paths, ("/forms", "post"), ("Idempotency-Key", "409"));
        AssertHeaderParamAndStatus(paths, ("/forms/import", "post"), ("Idempotency-Key", "409"));
        AssertHeaderParamAndStatus(paths, ("/forms/{formId}/versions/{formVersion}/reopen", "post"), ("Idempotency-Key", "409"));
        AssertHeaderParamAndStatus(paths, ("/forms/{formId}/versions/{formVersion}/publish", "post"), ("If-Match", "412"));
        AssertHeaderParamAndStatus(paths, ("/metadata/layers/{storageLayerId}/relationships", "put"), ("If-Match", "412"));
        AssertHeaderParamAndStatus(paths, ("/metadata/layers/relationships/batch", "put"), ("If-Match", "412"));

        paths.GetProperty("/metadata/layers/{storageLayerId}/relationships")
            .GetProperty("get").GetProperty("responses").GetProperty("200")
            .GetProperty("headers").TryGetProperty("ETag", out _).Should().BeTrue();
    }

    private static void AssertHeaderParamAndStatus(
        JsonElement paths,
        (string Path, string Method) route,
        (string Header, string Status) expected)
    {
        var op = paths.GetProperty(route.Path).GetProperty(route.Method);
        op.GetProperty("parameters").EnumerateArray()
            .Select(static p => p.TryGetProperty("name", out var n) ? n.GetString() : null)
            .Should().Contain(expected.Header,
                $"{route.Method.ToUpperInvariant()} {route.Path} must document {expected.Header}");
        op.GetProperty("responses").TryGetProperty(expected.Status, out _).Should().BeTrue(
            $"{route.Method.ToUpperInvariant()} {route.Path} must document HTTP {expected.Status}");
    }

    private static FormPackageLifecycleService CreateFormService(IFormPackageStore store)
        => new(
            store,
            new FormPackageValidator(
                Substitute.For<IFormTargetMetadataResolver>(),
                Options.Create(new LimitsOptions())),
            Substitute.For<IAuditLog>(),
            NullLogger<FormPackageLifecycleService>.Instance);

    private static DefaultHttpContext CreateDraftContext(string key, string formId)
    {
        var context = CreateHttpContext("POST");
        context.Request.Headers["Idempotency-Key"] = key;
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new FormPackageDocument
            {
                FormId = formId,
                Title = "Inspection",
                Target = new FormTargetDefinition { ServiceId = "svc", LayerId = 0 },
                Fields = []
            },
            FormPackageJsonContext.Default.FormPackageDocument);
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentType = "application/json";
        return context;
    }

    private static DefaultHttpContext CreateHttpContext(string method)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"))
        };
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static FormPackageVersion SampleFormVersion(string formId, int version, string etag)
        => new()
        {
            FormId = formId,
            Version = version,
            Status = FormPackageStatus.Draft,
            ETag = etag,
            ContentHash = "hash",
            PolicyHash = "policy",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Package = new FormPackageDocument
            {
                FormId = formId,
                Title = "Inspection",
                Target = new FormTargetDefinition { ServiceId = "svc", LayerId = 0 },
                Fields = []
            }
        };

    private static WorkflowPackage SampleWorkflowPackage(string packageId, DateTimeOffset updatedAt)
        => new()
        {
            PackageId = packageId,
            Name = "Original",
            Graph = new WorkflowGraph { Nodes = [], Edges = [] },
            CreatedAt = updatedAt,
            UpdatedAt = updatedAt
        };

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
