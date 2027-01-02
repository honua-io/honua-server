// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportRequesterTests
{
    private const string LostRole = "field-crew";
    private const string KeptRole = "export-reader";

    [UnitTest]
    public async Task ResolveCurrentAsync_RequesterThatLostARole_IsRefused()
    {
        var resolve = () => ResolveAsync(KeptRole);

        (await resolve.Should().ThrowAsync<ExportException>()).WithMessage(ExportRequester.NotConfirmed);
    }

    [UnitTest]
    public async Task ResolveCurrentAsync_RequesterWithTheirRoles_IsAccepted()
        => (await ResolveAsync(KeptRole, LostRole)).Should().NotBeNull();

    private static async Task<JobSecurityContext?> ResolveAsync(params string[] currentRoles)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IPrincipalMembershipSource>(new Membership(currentRoles))
            .BuildServiceProvider();
        var requester = new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, "crew-member"), new(ClaimTypes.Role, KeptRole), new(ClaimTypes.Role, LostRole)], "test"));
        var audit = new OperationAuditInfo
        {
            SubmitterSecurityContext = JobSecurityContextCapture.Capture(requester, new RbacOptions())
        };

        return await ExportRequester.ResolveCurrentAsync(audit, services, CancellationToken.None);
    }

    private sealed class Membership(string[] roles) : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(string principalId, CancellationToken cancellationToken = default)
            => Task.FromResult<PrincipalMembership?>(new(IsActive: true, roles));
    }
}
