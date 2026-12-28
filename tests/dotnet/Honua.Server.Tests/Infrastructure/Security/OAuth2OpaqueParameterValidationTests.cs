// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Security;

public sealed class OAuth2OpaqueParameterValidationTests
{
    private const string Base64UrlWithDoubleDash = "Zm9v--YmFy_c3RhdGU.c2Vzc2lvbi--aWQ";
    private const string Base64UrlWithCommandWord = "Zm9v-exec-YmFy_c3RhdGU";

    [UnitTheory]
    [InlineData("/sharing/rest/oauth2/callback", "state")]
    [InlineData("/sharing/rest/oauth2/authorize", "client_id")]
    [InlineData("/sharing/rest/oauth2/authorize", "state")]
    [InlineData("/sharing/rest/oauth2/authorize", "code_challenge")]
    [InlineData("/sharing/rest/oauth2/token", "client_id")]
    [InlineData("/sharing/rest/oauth2/token", "code_verifier")]
    [InlineData("/admin/auth/callback", "state")]
    [InlineData("/admin/auth/callback", "code")]
    [InlineData("/signin-oidc", "state")]
    [InlineData("/signin-oidc-azuread", "state")]
    [InlineData("/signin-oidc-google", "code")]
    public async Task OAuth2Route_OpaqueParameterWithDoubleDash_IsAdmitted(string path, string name)
    {
        (await InvokeAsync(path, name, Base64UrlWithDoubleDash)).Should().BeTrue();
        (await InvokeAsync(path, name, Base64UrlWithCommandWord)).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("client_id")]
    [InlineData("state")]
    [InlineData("code_challenge")]
    [InlineData("code_verifier")]
    public async Task OtherRoute_OpaqueOAuthParameterWithDoubleDash_IsStillInspected(string name)
    {
        (await InvokeAsync("/rest/services/test/FeatureServer/1/query", name, Base64UrlWithDoubleDash)).Should().BeFalse();
    }

    private static async Task<bool> InvokeAsync(string path, string name, string value)
    {
        await using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.QueryString = QueryString.Create(name, value);
        context.Response.Body = new MemoryStream();
        var passed = false;
        var middleware = new InputValidationMiddleware(
            _ =>
            {
                passed = true;
                return Task.CompletedTask;
            },
            NullLogger<InputValidationMiddleware>.Instance,
            Options.Create(new InputValidationOptions()),
            Options.Create(new LimitsOptions()));
        await middleware.InvokeAsync(context);
        return passed;
    }
}
