// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Scene;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed class SceneUploadReaderTests
{
    private static readonly SceneUploadLimit Limit = new(SceneSourceKind.CityGml, MaxFileBytes: 1000);

    [UnitTest]
    public async Task AdmitAndReadFormAsync_BudgetCannotHoldTheUpload_RefusesWithoutReadingTheBody()
    {
        var body = new UnreadableStream();
        var context = CreateContext(new SceneBudgetOptions { MaxAdmittedBytes = 500 }, body, contentLength: 600);

        var act = () => SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.AdmittedBytes);
        refusal.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        refusal.Requested.Should().Be(600);
        body.WasRead.Should().BeFalse();
    }

    [UnitTest]
    public async Task AdmitAndReadFormAsync_FileOverTheRouteLimit_IsATypedSourceLimit()
    {
        using var body = CreateUploadBody(fileBytes: 1001);
        var context = CreateContext(new SceneBudgetOptions(), body, contentLength: null);

        var act = () => SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        refusal.Maximum.Should().Be(1000);
        refusal.Requested.Should().Be(1001);
    }

    [UnitTest]
    public async Task AdmitAndReadFormAsync_NoDeclaredLength_AcceptsWhatTheBudgetCanHold()
    {
        using var body = CreateUploadBody(fileBytes: 500);
        var context = CreateContext(new SceneBudgetOptions { MaxAdmittedBytes = 500 }, body, contentLength: null);

        var (form, error) = await SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        error.Should().BeNull();
        form!.Files.Should().ContainSingle().Which.Length.Should().Be(500);
    }

    [UnitTest]
    public async Task AdmitAndReadFormAsync_NoDeclaredLengthAndFileOverTheBudget_IsATypedSourceLimit()
    {
        using var body = CreateUploadBody(fileBytes: 501);
        var context = CreateContext(new SceneBudgetOptions { MaxAdmittedBytes = 500 }, body, contentLength: null);

        var act = () => SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        refusal.Maximum.Should().Be(500);
    }

    [UnitTest]
    public async Task AdmitAndReadFormAsync_BoundaryTooLong_IsABadRequestNotASourceLimit()
    {
        using var body = CreateUploadBody(fileBytes: 1);
        var context = CreateContext(new SceneBudgetOptions(), body, contentLength: null);
        context.Request.ContentType = $"multipart/form-data; boundary={new string('b', 200)}";

        var (form, error) = await SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        form.Should().BeNull();
        error.Should().NotBeNull();
    }

    [UnitTest]
    public async Task AdmitAndReadFormAsync_StalledBody_IsAPreparationLimit()
    {
        using var body = new StalledStream();
        var budgets = new SceneBudgetOptions { MaxPreparationDuration = TimeSpan.FromMilliseconds(50) };
        var context = CreateContext(budgets, body, contentLength: 600);

        var act = () => SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        (await act.Should().ThrowAsync<SceneLimitExceededException>())
            .Which.Diagnostic.Limit.Should().Be(SceneLimit.PreparationDuration);
    }

    [UnitTest]
    public async Task BudgetFilter_FileOverTheRouteLimit_ClosesTheJobAsLimitExceeded()
    {
        using var body = CreateUploadBody(fileBytes: 1001);
        var ledger = new RecordingSceneJobLedger();
        var context = CreateContext(new SceneBudgetOptions(), body, contentLength: null, ledger);

        await new SceneJobBudgetFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(context),
            async _ => await SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None));

        ledger.Closures.Should().ContainSingle().Which.Outcome.Should().Be(SceneJobOutcome.LimitExceeded);
    }

    private static MemoryStream CreateUploadBody(int fileBytes)
        => new(System.Text.Encoding.ASCII.GetBytes(
            $"--scene\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.gml\"\r\n\r\n{new string('x', fileBytes)}\r\n--scene--\r\n"));

    private static DefaultHttpContext CreateContext(
        SceneBudgetOptions budgets, Stream body, long? contentLength, RecordingSceneJobLedger? ledger = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(SceneJobTestSupport.CreateBudget(budgets, ledger))
                .BuildServiceProvider(),
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "multipart/form-data; boundary=scene";
        context.Request.ContentLength = contentLength;
        context.Request.Body = body;
        return context;
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class UnreadableStream : MemoryStream
    {
        public bool WasRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            throw new InvalidOperationException("The body must not be read.");
        }
    }
}
