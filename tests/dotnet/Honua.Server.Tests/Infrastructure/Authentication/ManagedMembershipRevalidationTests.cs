// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class ManagedMembershipRevalidationTests
{
    private const string Issuer = "https://issuer.example.com";

    [UnitTest]
    public async Task OidcTransformation_ReplacesRolesAndRejectsDeprovisionedUsers()
    {
        var users = new InMemoryUserStore();
        var created = await users.CreateUserAsync(
            new ScimUserProvisioning
            {
                UserName = "ada",
                ExternalId = "ada-sub",
                ExternalIssuer = Issuer,
                DisplayName = "Ada",
                Roles = ["admin"],
            },
            CancellationToken.None);
        Assert.NotNull(created);
        var source = new ManagedUserPrincipalMembershipSource(users, NullLogger<ManagedUserPrincipalMembershipSource>.Instance);
        var transformation = new OidcClaimsTransformation(
            Options.Create(new OidcAuthenticationOptions()),
            NullLogger<OidcClaimsTransformation>.Instance,
            new ServiceCollection().BuildServiceProvider(),
            source);

        var active = await transformation.TransformAsync(Principal());
        Assert.True(active.Identity!.IsAuthenticated);
        Assert.True(active.IsInRole("admin"));

        await users.UpdateUserRolesAsync("ada", ["viewer"], CancellationToken.None);
        var demoted = await transformation.TransformAsync(Principal());
        Assert.True(demoted.Identity!.IsAuthenticated);
        Assert.True(demoted.IsInRole("viewer"));
        Assert.False(demoted.IsInRole("admin"));

        Assert.True(await users.DeprovisionUserAsync("ada", CancellationToken.None));
        var deprovisioned = await transformation.TransformAsync(Principal());
        Assert.False(deprovisioned.Identity!.IsAuthenticated);
        Assert.False(deprovisioned.IsInRole("admin"));
    }

    [UnitTest]
    public async Task PortalTokenTransformation_DropsRolesWhenTheSourceFails()
    {
        var source = new ThrowingMembership();
        var transformation = new ManagedMembershipClaimsTransformation(source);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "ada-sub"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("auth_type", "portal-token"),
            ],
            authenticationType: "PortalToken");

        var result = await transformation.TransformAsync(new ClaimsPrincipal(identity));

        Assert.False(result.Identity!.IsAuthenticated);
        Assert.False(result.IsInRole("admin"));
    }

    [UnitTheory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ApplyAsync_IdentityProviderPrincipalWithoutIssuer_IsNotMatchedByUserId(string authType)
    {
        var users = new InMemoryUserStore();
        await users.CreateUserAsync(
            new ScimUserProvisioning { UserName = "ada", ExternalId = "other-sub", ExternalIssuer = Issuer, Roles = ["admin"] },
            CancellationToken.None);
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "ada"), new Claim("auth_type", authType)],
            authenticationType: "AdminSession");

        var result = await ManagedMembershipRevalidation.ApplyAsync(
            new ClaimsPrincipal(identity), new ManagedUserPrincipalMembershipSource(users, NullLogger<ManagedUserPrincipalMembershipSource>.Instance));

        Assert.False(result.Identity!.IsAuthenticated);
        Assert.False(result.IsInRole("admin"));
    }

    [UnitTest]
    public async Task ResolveMembershipAsync_WhenTheStoreFails_LogsTheCauseAndStillFails()
    {
        var users = Substitute.For<IUserStore>();
        users.GetUserByPrincipalIdAsync(default!, default, default)
            .ReturnsForAnyArgs(Task.FromException<ManagedUser?>(new InvalidOperationException("store offline")));
        var logger = new Honua.TestKit.Helpers.RecordingLogger<ManagedUserPrincipalMembershipSource>();
        var source = new ManagedUserPrincipalMembershipSource(users, logger);

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ResolveMembershipAsync("ada", Issuer));

        Assert.Equal("store offline", Assert.Single(logger.Entries).Exception?.Message);
    }

    private static ClaimsPrincipal Principal()
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "ada-sub"),
                new Claim("iss", Issuer),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            authenticationType: "oidc");
        return new ClaimsPrincipal(identity);
    }

    private sealed class ThrowingMembership : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(string principalId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("membership store unavailable");

        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            string? issuer,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("membership store unavailable");
    }
}
