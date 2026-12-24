// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PortalTokenFormLimitTests
{
    private const string Referer = "https://native-proof.example/";
    private const int PreAuthenticationCeilingBytes = 1_048_576;

    private static readonly byte[] UncredentialedEditForm =
        Encoding.UTF8.GetBytes("f=json&adds=" + new string('a', 20_000_000));

    [UnitTest]
    public async Task AuthenticateAsync_ChunkedFormOverReadOnlyCeiling_StopsAtBodyLimitWithoutAuthenticating()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var chunk = new string('a', 24 * 1024);
        var formBuilder = new StringBuilder();
        for (var i = 0; i < 60; i++)
        {
            formBuilder.Append('k').Append(i).Append('=').Append(chunk).Append('&');
        }

        formBuilder.Append("token=").Append(Uri.EscapeDataString(issued.Token));
        var payload = Encoding.UTF8.GetBytes(formBuilder.ToString());
        using var nonSeekable = new CountingNonSeekableStream(payload);

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/rest/services/test/FeatureServer/0/query";
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.ContentLength = null;
        context.Request.Headers.Referer = Referer;
        context.Request.Body = nonSeekable;
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute()),
            "query"));

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeFalse();
        nonSeekable.BytesRead.Should().BeLessThan(payload.Length);
        nonSeekable.BytesRead.Should().BeLessThanOrEqualTo(1_048_576 + 131_072);
    }

    [UnitTest]
    public Task AuthenticateAsync_EditFormOverOneMibWithContentLength_ReadsTheTokenAndLeavesTheBodyReadable()
        => AssertEditFormTokenIsReadAsync(payload => payload.Length);

    [UnitTest]
    public Task AuthenticateAsync_ChunkedEditFormOverOneMib_ReadsTheTokenAndLeavesTheBodyReadable()
        => AssertEditFormTokenIsReadAsync(_ => null);

    private static async Task AssertEditFormTokenIsReadAsync(Func<byte[], long?> declaredContentLength)
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var payload = EditForm("token=" + Uri.EscapeDataString(issued.Token));
        var context = CreateEditContext(services, payload);
        context.Request.ContentLength = declaredContentLength(payload);

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeTrue();
        using var replayed = new MemoryStream();
        await context.Request.Body.CopyToAsync(replayed);
        replayed.ToArray().Should().Equal(payload);
    }

    [UnitTest]
    public async Task AuthenticateAsync_ChunkedEditFormWithoutCredentials_StopsAtThePreAuthenticationCeiling()
    {
        var context = CreateEditContext(CreateServices(), UncredentialedEditForm);

        await AssertAnonymousWithinThePreAuthenticationCeilingAsync(context);
    }

    [UnitTest]
    public async Task AuthenticateAsync_DeclaredLengthEditFormWithoutCredentials_StopsAtThePreAuthenticationCeiling()
    {
        var context = CreateEditContext(CreateServices(), UncredentialedEditForm);
        context.Request.ContentLength = UncredentialedEditForm.Length;

        await AssertAnonymousWithinThePreAuthenticationCeilingAsync(context);
    }

    private static async Task AssertAnonymousWithinThePreAuthenticationCeilingAsync(DefaultHttpContext context)
    {
        var body = (CountingNonSeekableStream)context.Request.Body;

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().BeNull();
        body.BytesRead.Should().BeLessThanOrEqualTo(PreAuthenticationCeilingBytes);
    }

    [UnitTest]
    public async Task AuthenticateAsync_TokenCutOffByThePreAuthenticationCeiling_IsNotPresentedAsACredential()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        const string Prefix = "f=json&adds=";
        const string TokenField = "&token=";
        var tokenBytesInsideCeiling = issued.Token.Length / 2;
        var filler = PreAuthenticationCeilingBytes - Prefix.Length - TokenField.Length - tokenBytesInsideCeiling;
        var payload = Encoding.UTF8.GetBytes(Prefix + new string('a', filler) + TokenField + issued.Token);
        using var body = new CountingNonSeekableStream(payload);
        var context = CreateEditContext(services, body);

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().BeNull();
    }

    [UnitTest]
    public async Task AuthenticateAsync_TokenEndingJustInsideThePreAuthenticationCeiling_IsRead()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        const string Prefix = "f=json&adds=";
        var tokenField = "&token=" + issued.Token;
        var filler = PreAuthenticationCeilingBytes - 1 - Prefix.Length - tokenField.Length;
        var payload = Encoding.UTF8.GetBytes(Prefix + new string('a', filler) + tokenField);
        var context = CreateEditContext(services, payload);

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public async Task AuthenticateAsync_DifferentTokenPastThePreAuthenticationCeiling_IsRefused()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var context = CreateEditContext(services, EditForm("token=" + Uri.EscapeDataString(issued.Token), "&token=other"));

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Contain("Conflicting");
    }

    [UnitTest]
    public async Task AuthenticateAsync_SameTokenRepeatedPastThePreAuthenticationCeiling_IsAccepted()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var token = "token=" + Uri.EscapeDataString(issued.Token);
        var context = CreateEditContext(services, EditForm(token, "&" + token));

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public async Task AuthenticateAsync_EditFormWithConflictingTokens_IsRefused()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var token = Uri.EscapeDataString(issued.Token);
        var context = CreateEditContext(services, EditForm($"token={token}&Token=other&token={token}"));

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Contain("Conflicting");
    }

    [UnitTest]
    public async Task AuthenticateAsync_RecordedFormToken_IsRecognized()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);

        (await IsRecordedAfterFormSignInAsync(services, issued.Token, recordedToken: issued.Token)).Should().BeTrue();
    }

    [UnitTest]
    public async Task AuthenticateAsync_FormTokenThatWasNotRecorded_IsNotRecognized()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);

        (await IsRecordedAfterFormSignInAsync(services, issued.Token, recordedToken: "another-credential")).Should().BeFalse();
    }

    private static async Task<bool> IsRecordedAfterFormSignInAsync(ServiceProvider services, string formToken, string recordedToken)
    {
        var registry = new McpAgentTokenRegistry();
        registry.RecordToken(recordedToken);
        var context = CreateEditContext(services, Encoding.UTF8.GetBytes("f=json&token=" + Uri.EscapeDataString(formToken)));

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeTrue();
        return registry.IsRecordedRequest(context);
    }

    [UnitTest]
    public async Task AuthenticateAsync_PercentEncodedTokenField_IsRead()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var encodedToken = string.Concat(issued.Token.Select(character => $"%{(int)character:X2}"));
        var context = CreateEditContext(services, Encoding.UTF8.GetBytes($"f=json&to%6Ben={encodedToken}&where=a=b"));

        var result = await context.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);

        result.Succeeded.Should().BeTrue();
    }

    private static byte[] EditForm(string tokenFields, string fieldsAfterTheEdits = "")
        => Encoding.UTF8.GetBytes("f=json&" + tokenFields + "&adds=" + new string('a', 1_500_000) + fieldsAfterTheEdits);

    private static DefaultHttpContext CreateEditContext(IServiceProvider services, byte[] payload)
        => CreateEditContext(services, new CountingNonSeekableStream(payload));

    private static DefaultHttpContext CreateEditContext(IServiceProvider services, Stream body)
    {
        var context = CreateChunkedContext(services, "/rest/services/test/FeatureServer/0/applyEdits", body);
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute(), HandlerAuthorizedEndpointMetadata.Instance),
            "applyEdits"));
        return context;
    }

    [UnitTest]
    public async Task AuthenticateAsync_AuthorizedEndpointOrUnmatchedRoute_SkipsFormTokenBuffering()
    {
        await using var services = CreateServices();
        var issued = await IssueAsync(services);
        var payload = Encoding.UTF8.GetBytes("token=" + Uri.EscapeDataString(issued.Token));

        using var authorizedStream = new CountingNonSeekableStream(payload);
        var authorizedContext = CreateChunkedContext(services, "/api/v1/operations/op-1/cancel", authorizedStream);
        authorizedContext.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute()),
            "cancel-operation"));

        var authResult = await authorizedContext.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);
        authResult.Succeeded.Should().BeFalse();
        authorizedStream.BytesRead.Should().Be(0);

        using var unmatchedStream = new CountingNonSeekableStream(payload);
        var unmatchedContext = CreateChunkedContext(services, "/rest/services/unmatched/route", unmatchedStream);
        unmatchedContext.Features.Set<IEndpointFeature>(new NullEndpointFeature());

        var unmatchedResult = await unmatchedContext.AuthenticateAsync(PortalTokenAuthenticationExtensions.PortalTokenScheme);
        unmatchedResult.Succeeded.Should().BeFalse();
        unmatchedStream.BytesRead.Should().Be(0);
    }

    private static DefaultHttpContext CreateChunkedContext(
        IServiceProvider services,
        string path,
        Stream body)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.ContentLength = null;
        context.Request.Headers.Referer = Referer;
        context.Request.Body = body;
        return context;
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ISecurityTokenStore>(new InMemorySecurityTokenStore())
            .AddSingleton<IPortalTokenIssuer, PortalTokenIssuer>()
            .AddSingleton(Options.Create(new PortalTokenAuthenticationOptions { Enabled = true, RequireHttps = false }));
        services.AddAuthentication(PortalTokenAuthenticationExtensions.PortalTokenScheme)
            .AddScheme<AuthenticationSchemeOptions, PortalTokenAuthenticationHandler>(
                PortalTokenAuthenticationExtensions.PortalTokenScheme, _ => { });
        return services.BuildServiceProvider();
    }

    private static Task<PortalTokenIssuance> IssueAsync(ServiceProvider services)
        => services.GetRequiredService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                "portal-limit-user",
                "Portal Limit User",
                null,
                ["reader"],
                PortalTokenClientType.Referer,
                Referer,
                DateTimeOffset.UtcNow.AddMinutes(5)),
            CancellationToken.None);

    private sealed class NullEndpointFeature : IEndpointFeature
    {
        public Endpoint? Endpoint { get; set; }
    }

    private sealed class CountingNonSeekableStream(byte[] payload) : Stream
    {
        private int _position;

        public int BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, payload.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            Buffer.BlockCopy(payload, _position, buffer, offset, available);
            _position += available;
            BytesRead += available;
            return available;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var available = Math.Min(buffer.Length, payload.Length - _position);
            if (available <= 0)
            {
                return ValueTask.FromResult(0);
            }

            payload.AsSpan(_position, available).CopyTo(buffer.Span);
            _position += available;
            BytesRead += available;
            return ValueTask.FromResult(available);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
