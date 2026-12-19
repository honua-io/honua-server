// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.GeoServices.FeatureServer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.UnitTests.Source.VersionManagementServer;

public sealed class FeatureServerVersioningShadowingTests
{
    [Fact]
    public async Task ResolveQueryVersionAsync_BareNameShadowedByOlderPrivateVersion_ResolvesVisiblePublicVersion()
    {
        var privateVersion = new GdbVersion
        {
            VersionId = Guid.NewGuid(),
            VersionName = "sprint1",
            Owner = "alice",
            Access = VersionAccess.Private,
            State = VersionState.Active,
            CommonAncestorGeneration = 0,
            BranchGeneration = 0,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            ModifiedAt = DateTimeOffset.UtcNow.AddHours(-2),
        };
        var publicVersion = new GdbVersion
        {
            VersionId = Guid.NewGuid(),
            VersionName = "sprint1",
            Owner = "bob",
            Access = VersionAccess.Public,
            State = VersionState.Active,
            CommonAncestorGeneration = 0,
            BranchGeneration = 0,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            ModifiedAt = DateTimeOffset.UtcNow.AddHours(-1),
        };

        var context = CreateContext("charlie", new FakeVersionManager([privateVersion, publicVersion]));

        var (resolved, error) = await FeatureServerVersioning.ResolveQueryVersionAsync(
            context, "sprint1", CancellationToken.None);

        error.Should().BeNull("a hidden private version must not shadow a visible public version with the same bare name");
        resolved.Should().NotBeNull();
        resolved!.Value.VersionId.Should().Be(publicVersion.VersionId);
    }

    [Fact]
    public async Task ResolveQueryVersionAsync_QualifiedPrivateVersionOfAnotherOwner_StillReturnsNotFound()
    {
        var privateVersion = new GdbVersion
        {
            VersionId = Guid.NewGuid(),
            VersionName = "sprint1",
            Owner = "alice",
            Access = VersionAccess.Private,
            State = VersionState.Active,
            CommonAncestorGeneration = 0,
            BranchGeneration = 0,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            ModifiedAt = DateTimeOffset.UtcNow.AddHours(-2),
        };
        var publicVersion = new GdbVersion
        {
            VersionId = Guid.NewGuid(),
            VersionName = "sprint1",
            Owner = "bob",
            Access = VersionAccess.Public,
            State = VersionState.Active,
            CommonAncestorGeneration = 0,
            BranchGeneration = 0,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            ModifiedAt = DateTimeOffset.UtcNow.AddHours(-1),
        };

        var context = CreateContext("charlie", new FakeVersionManager([privateVersion, publicVersion]));

        var (resolved, error) = await FeatureServerVersioning.ResolveQueryVersionAsync(
            context, "alice.sprint1", CancellationToken.None);

        resolved.Should().BeNull();
        error.Should().NotBeNull();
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

    private sealed class FakeVersionManager(IReadOnlyList<GdbVersion> versions) : IVersionManager
    {
        public bool SupportsVersioning => true;
        public Task<IReadOnlyList<GdbVersion>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(versions);
        public Task<VersionContext?> ResolveAsync(string? gdbVersion, CancellationToken cancellationToken = default)
            => ResolveAsync(gdbVersion, null, cancellationToken);

        public Task<VersionContext?> ResolveAsync(
            string? gdbVersion, string? callerOwner, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(gdbVersion))
            {
                return Task.FromResult<VersionContext?>(VersionContext.Default);
            }

            var match = versions
                .Where(v => string.Equals($"{v.Owner}.{v.VersionName}", gdbVersion, StringComparison.OrdinalIgnoreCase)
                    || (!gdbVersion.Contains('.') && string.Equals(v.VersionName, gdbVersion, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(v => string.Equals(v.Owner, callerOwner, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(v => v.CreatedAt)
                .Cast<GdbVersion?>()
                .FirstOrDefault();
            return Task.FromResult<VersionContext?>(match is { } found ? VersionContext.ForVersion(found) : null);
        }

        public Task<GdbVersion> CreateAsync(CreateVersionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid versionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GdbVersion?> AlterAsync(AlterVersionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<VersionReconcileResult> ReconcileAsync(Guid versionId, VersionReconcilePolicy policy = VersionReconcilePolicy.None, VersionConflictDetection detection = VersionConflictDetection.ByAttribute, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VersionReconcileConflict>> GetPendingConflictsAsync(Guid versionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<VersionConflictResolutionResult> ResolveConflictsAsync(Guid versionId, IReadOnlyList<VersionConflictResolution> resolutions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<VersionPostResult> PostAsync(Guid versionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
