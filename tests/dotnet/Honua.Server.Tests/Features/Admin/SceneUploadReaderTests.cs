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

    [UnitTheory]
    [InlineData(600L)]
    [InlineData(null)]
    public async Task AdmitAndReadFormAsync_BudgetCannotHoldTheUpload_RefusesWithoutReadingTheBody(long? contentLength)
    {
        var body = new UnreadableStream();
        var context = CreateContext(new SceneBudgetOptions { MaxAdmittedBytes = 500 }, body, contentLength);

        var act = () => SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.AdmittedBytes);
        refusal.Requested.Should().Be(contentLength ?? Limit.MaxFileBytes);
        body.WasRead.Should().BeFalse();
    }

    [UnitTest]
    public async Task AdmitAndReadFormAsync_FileOverTheRouteLimit_IsATypedSourceLimit()
    {
        const string boundary = "scene";
        using var body = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.gml\"\r\n\r\n{new string('x', 1001)}\r\n--{boundary}--\r\n"));
        var context = CreateContext(new SceneBudgetOptions(), body, contentLength: null);

        var act = () => SceneUploadReader.AdmitAndReadFormAsync(context, Limit, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        refusal.Maximum.Should().Be(1000);
        refusal.Requested.Should().Be(1001);
    }

    private static DefaultHttpContext CreateContext(SceneBudgetOptions budgets, Stream body, long? contentLength)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(new SceneJobBudget(SceneJobTestSupport.CreateControl(budgets)))
                .BuildServiceProvider(),
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "multipart/form-data; boundary=scene";
        context.Request.ContentLength = contentLength;
        context.Request.Body = body;
        return context;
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
