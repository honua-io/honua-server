// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VersionManagementServer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.FeatureServer;

// An absent, empty, or SDE.DEFAULT version skips the entitlement check and stays on the non-versioned path; a named version is Pro-gated, Postgres-only, and must exist.
internal static class FeatureServerVersioning
{
    public static async Task<(VersionContext? Version, IResult? Error)> ResolveEditVersionAsync(
        HttpContext context,
        string? gdbVersion,
        CancellationToken cancellationToken)
    {
        var (resolved, error, named) = await ResolveAsync(context, gdbVersion, cancellationToken).ConfigureAwait(false);

        // A visible version is not necessarily writable: protected versions are read-only to
        // everyone except their owner and administrators, matching VMS lifecycle rules.
        if (named is { } version && !AcceptsEditsFrom(version, context))
        {
            return (null, StandardErrorHelpers.CreateForbidden(
                context, $"Version '{gdbVersion}' accepts edits only from its owner or an administrator."));
        }

        return (resolved, error);
    }

    public static async Task<(VersionContext? Version, IResult? Error)> ResolveQueryVersionAsync(
        HttpContext context,
        string? gdbVersion,
        CancellationToken cancellationToken)
    {
        var (resolved, error, _) = await ResolveAsync(context, gdbVersion, cancellationToken).ConfigureAwait(false);
        return (resolved, error);
    }

    public static bool IsDefaultVersion(string? gdbVersion)
        => string.IsNullOrWhiteSpace(gdbVersion)
           || gdbVersion.Trim().Equals("sde.default", StringComparison.OrdinalIgnoreCase);

    private static bool AcceptsEditsFrom(GdbVersion version, HttpContext context)
        => VersionAccessPolicy.IsOpenToEveryEditor(version)
           || VersionAccessPolicy.CanManageVersion(
               version, VersionSessionOwner.ResolveCallerOwner(context), ServiceDataEditorAuthorization.IsAdminPrincipal(context));

    // Named is the visible version a named request resolved to; it is null on the DEFAULT path and on every error.
    private static async Task<(VersionContext? Version, IResult? Error, GdbVersion? Named)> ResolveAsync(
        HttpContext context,
        string? gdbVersion,
        CancellationToken cancellationToken)
    {
        if (IsDefaultVersion(gdbVersion))
        {
            return (VersionContext.Default, null, null);
        }

        var (versionManager, gateError) = ResolveVersionManager(context);
        if (gateError is not null)
        {
            return (null, gateError, null);
        }

        var visibility = ServiceDataEditorAuthorization.IsAdminPrincipal(context)
            ? VersionVisibilityScope.IncludePrivate
            : VersionVisibilityScope.CallerVisible;
        var lookup = new VersionIdentityLookup(gdbVersion, VersionSessionOwner.ResolveCallerOwner(context), visibility);
        var version = await versionManager!.ResolveVisibleAsync(lookup, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return (null, StandardErrorHelpers.CreateNotFound(context, $"Version '{gdbVersion}' was not found."), null);
        }

        return (VersionContext.ForVersion(version.Value), null, version.Value);
    }

    private static (IVersionManager? Manager, IResult? Error) ResolveVersionManager(HttpContext context)
    {
        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return (null, entitlementGate);
        }

        var versionManager = context.RequestServices.GetRequiredService<IVersionManager>();
        if (!versionManager.SupportsVersioning)
        {
            return (null, StandardErrorHelpers.CreateNotImplemented(
                context,
                "Branch versioning is not supported by the configured data provider.",
                ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]));
        }

        return (versionManager, null);
    }
}
