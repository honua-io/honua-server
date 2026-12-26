// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.Sharing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Sharing;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class PortalGroupIdentityTests
{
    [UnitTest]
    public async Task GroupReadsAndUserGroups_UseSubjectId_ForOwnerMemberAdminAndRejectSpoofedClaims()
    {
        var store = new InMemoryPortalGroupStore();
        var group = await store.CreateAsync(
            new PortalGroupRegistration("Private Crew", "ops", PortalGroupAccess.Private, []),
            "alice-sub",
            CancellationToken.None);
        await store.AddUsersAsync(group.Id, ["bob-sub"], CancellationToken.None);

        var owner = CreateUser("alice-sub", "alice");
        var member = CreateUser("bob-sub", "bob");
        var admin = CreateUser("admin-sub", "admin", "admin");
        var spoof = CreateUserWithExtraSubject("mallory-sub", "alice-sub", "alice-sub");

        var (ownerStatus, ownerBody) = await GetGroupAsync(store, group.Id, owner);
        ownerStatus.Should().Be(StatusCodes.Status200OK);
        ownerBody.Should().Contain("bob-sub");
        (await GetUserGroupsAsync(store, owner, "alice")).Select(g => g.Id).Should().Equal(group.Id);

        var (memberStatus, memberBody) = await GetGroupAsync(store, group.Id, member);
        memberStatus.Should().Be(StatusCodes.Status200OK);
        memberBody.Should().Contain("alice-sub");
        (await GetUserGroupsAsync(store, member, "bob")).Select(g => g.Id).Should().Equal(group.Id);

        var (adminStatus, adminBody) = await GetGroupAsync(store, group.Id, admin);
        adminStatus.Should().Be(StatusCodes.Status200OK);
        adminBody.Should().Contain("bob-sub");

        var (spoofStatus, _) = await GetGroupAsync(store, group.Id, spoof);
        spoofStatus.Should().Be(StatusCodes.Status404NotFound);
        (await GetUserGroupsAsync(store, spoof, "alice-sub")).Should().BeEmpty();
    }

    private static ClaimsPrincipal CreateUser(string subject, string readable, string? role = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, subject),
            new(ClaimTypes.Name, readable),
            new("preferred_username", readable),
        };
        if (role is not null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth", ClaimTypes.Name, ClaimTypes.Role));
    }

    private static ClaimsPrincipal CreateUserWithExtraSubject(string subject, string readable, string extraSub)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, subject),
            new(ClaimTypes.Name, readable),
            new("preferred_username", readable),
            new("sub", extraSub),
        };

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth", ClaimTypes.Name, ClaimTypes.Role));
    }

    private static async Task<(int StatusCode, string Body)> GetGroupAsync(
        IPortalGroupStore store, string groupId, ClaimsPrincipal user)
    {
        var context = CreateContext(user);
        var result = await SharingCommunityEndpoints.HandleGetGroupAsync(
            context, groupId, store, NullLogger<SharingRestLog>.Instance);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static Task<IReadOnlyList<GroupResponse>> GetUserGroupsAsync(
        IPortalGroupStore store, ClaimsPrincipal user, string username)
        => SharingCommunityEndpoints.GetUserGroupsAsync(
            CreateContext(user), store, username, CancellationToken.None);

    private static DefaultHttpContext CreateContext(ClaimsPrincipal user)
    {
        var config = new ConfigurationBuilder().Build();
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns((string?)null);
        var entitlements = Substitute.For<ILicenseEntitlementService>();
        entitlements.CheckEntitlement(Arg.Any<string>()).Returns(call =>
            new LicenseEntitlementDecision(
                call.Arg<string>(), true, HonuaEdition.Pro, LicenseValidationState.Valid, null, string.Empty));
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(tenant)
            .AddSingleton(entitlements)
            .AddLogging()
            .BuildServiceProvider();
        return new DefaultHttpContext
        {
            User = user,
            RequestServices = services,
            Response = { Body = new MemoryStream() },
        };
    }
}
