// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.Source.VersionManagementServer;

public sealed class FeatureServerVersioningShadowingTests
{
    [UnitTest]
    public async Task ResolveQueryVersionAsync_BareNameShadowedByOlderPrivateVersion_DelegatesVisibilityToSharedResolver()
    {
        var (_, publicVersion) = CreateShadowedVersions();
        var manager = CreateVisibleResolverMock(lookup =>
            lookup.GdbVersion == "sprint1" && lookup.CallerOwner == "charlie" && lookup.Visibility == VersionVisibilityScope.CallerVisible
                ? publicVersion
                : null);

        var (resolved, error) = await FeatureServerVersioning.ResolveQueryVersionAsync(
            CreateContext("charlie", manager), "sprint1", CancellationToken.None);

        error.Should().BeNull("a hidden private version must not shadow a visible public version with the same bare name");
        resolved.Should().NotBeNull();
        resolved!.Value.VersionId.Should().Be(publicVersion.VersionId);
    }

    [UnitTest]
    public async Task ResolveQueryVersionAsync_QualifiedPrivateVersionOfAnotherOwner_ReturnsNotFound()
    {
        var manager = CreateVisibleResolverMock(_ => null);

        var (resolved, error) = await FeatureServerVersioning.ResolveQueryVersionAsync(
            CreateContext("charlie", manager), "alice.sprint1", CancellationToken.None);

        resolved.Should().BeNull();
        error.Should().NotBeNull();
    }

    private static (GdbVersion Private, GdbVersion Public) CreateShadowedVersions()
    {
        var now = DateTimeOffset.UtcNow;
        var privateVersion = new GdbVersion
        {
            VersionId = Guid.NewGuid(),
            VersionName = "sprint1",
            Owner = "alice",
            Access = VersionAccess.Private,
            State = VersionState.Active,
            CommonAncestorGeneration = 0,
            BranchGeneration = 0,
            CreatedAt = now.AddHours(-2),
            ModifiedAt = now.AddHours(-2),
        };
        var publicVersion = privateVersion with
        {
            VersionId = Guid.NewGuid(),
            Owner = "bob",
            Access = VersionAccess.Public,
            CreatedAt = now.AddHours(-1),
            ModifiedAt = now.AddHours(-1),
        };
        return (privateVersion, publicVersion);
    }

    private static IVersionManager CreateVisibleResolverMock(Func<VersionIdentityLookup, GdbVersion?> resolver)
    {
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ResolveVisibleAsync(Arg.Any<VersionIdentityLookup>(), Arg.Any<CancellationToken>())
            .Returns(call => resolver(call.Arg<VersionIdentityLookup>()));
        return manager;
    }

    private static DefaultHttpContext CreateContext(string userName, IVersionManager versionManager)
    {
        var services = new ServiceCollection();
        services.AddOptions<Honua.Infrastructure.Authentication.RbacOptions>();
        services.AddSingleton<ILicenseEntitlementService>(new ActiveEntitlementService());
        services.AddSingleton(versionManager);
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, userName)], "test")),
        };
    }

    private sealed class ActiveEntitlementService : ILicenseEntitlementService
    {
        public LicenseSnapshot GetSnapshot() => throw new NotSupportedException();

        public LicenseEntitlementDecision CheckEntitlement(string entitlementKey)
            => new(entitlementKey, true, HonuaEdition.Enterprise, LicenseValidationState.Valid, HonuaEdition.Pro, string.Empty);
    }
}
