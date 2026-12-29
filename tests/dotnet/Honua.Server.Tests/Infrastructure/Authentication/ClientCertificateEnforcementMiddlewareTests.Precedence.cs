// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed partial class ClientCertificateEnforcementMiddlewareTests
{
    [UnitTheory]
    [InlineData("Authorization", "Bearer eyJ.non-admin.token")]
    [InlineData("X-API-Key", "honua_key_non_admin")]
    [InlineData("Cookie", "honua_admin_session=session-cookie-value")]
    public async Task InvokeAsync_ExplicitCredentialPresent_DoesNotProjectAmbientClientCertificateUser(
        string headerName,
        string headerValue)
    {
        using var certificate = CreateCertificate();
        var context = CreateContext(certificate);
        context.Request.Headers[headerName] = headerValue;
        var certAdmin = CreatePrincipal("mtls-admin");
        var validator = new StubValidator(ClientCertificateValidationResult.Success(
            certAdmin, "prod-native", "prod-admin", "prod", "FP", "HASH", 30, "mtls-admin"));
        var middleware = CreateMiddleware(
            validator,
            new ClientCertificateAuthenticationOptions { Mode = ClientCertificateAuthenticationMode.Optional, EnvironmentId = "prod" },
            _ => Task.CompletedTask);

        await middleware.InvokeAsync(context);

        context.User.Identity?.IsAuthenticated.Should().NotBe(true);
        context.Items[ClientCertificateHttpContextItems.ValidationResult]
            .Should().BeOfType<ClientCertificateValidationResult>().Which.Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public async Task InvokeAsync_CertOnlyRequest_RunsRegisteredClaimsTransformationsBeforeAssigningUser()
    {
        using var certificate = CreateCertificate();
        var services = new ServiceCollection();
        services.AddSingleton<IClaimsTransformation>(new StampingClaimsTransformation());
        var context = CreateContext(certificate);
        context.RequestServices = services.BuildServiceProvider();
        var principal = CreatePrincipal("mtls-user");
        var validator = new StubValidator(ClientCertificateValidationResult.Success(
            principal, "prod-native", "prod-user", "prod", "FP", "HASH", 30, "mtls-user"));
        var middleware = CreateMiddleware(
            validator,
            new ClientCertificateAuthenticationOptions { Mode = ClientCertificateAuthenticationMode.Optional, EnvironmentId = "prod" },
            _ => Task.CompletedTask);

        await middleware.InvokeAsync(context);

        context.User.FindFirstValue("honua:test_transformed").Should().Be("true");
    }

    [UnitTest]
    public void AddOidcAuthorization_AdminPolicy_ExcludesAmbientClientCertificateScheme()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        services.AddAuthorization(options =>
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireRole("admin")));
        services.AddOidcAuthorization(config);

        using var provider = services.BuildServiceProvider();
        var policy = provider.GetRequiredService<IOptions<AuthorizationOptions>>()
            .Value.GetPolicy(AuthenticationExtensions.AdminPolicy);

        policy.Should().NotBeNull();
        policy!.AuthenticationSchemes.Should().Contain(OidcAuthenticationExtensions.CompositeScheme);
        policy.AuthenticationSchemes.Should().NotContain(ClientCertificateAuthenticationDefaults.AuthenticationScheme);
    }

    private sealed class StampingClaimsTransformation : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            var clone = principal.Clone();
            ((ClaimsIdentity)clone.Identity!).AddClaim(new Claim("honua:test_transformed", "true"));
            return Task.FromResult(clone);
        }
    }
}
