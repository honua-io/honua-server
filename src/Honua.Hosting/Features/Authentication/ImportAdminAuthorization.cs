// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Infrastructure.Authentication;

// Inputs for evaluating dataset import admin write and OAuth scope authority for a specific load mode.
public sealed record ImportAuthorizationRequest(
    HttpContext TransportContext,
    ClaimsPrincipal Principal,
    ImportLoadMode LoadMode);

// Canonical authorization seam for dataset import operations across REST and MCP adapters.
public static class ImportAdminAuthorization
{
    public static Task<bool> IsAuthorizedAsync(
        HttpContext transportContext,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
        => IsAuthorizedAsync(
            new ImportAuthorizationRequest(transportContext, principal, ImportLoadMode.CreateOnly),
            cancellationToken);

    public static async Task<bool> IsAuthorizedAsync(
        ImportAuthorizationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.TransportContext);
        ArgumentNullException.ThrowIfNull(request.Principal);

        if (ResolveRequirements(request.LoadMode) is not { } requirements)
        {
            return false;
        }

        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                request.TransportContext,
                request.Principal,
                requirements.SideEffect,
                cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (!OperatorScopeCatalog.IsScopeGoverned(request.Principal))
        {
            return true;
        }

        var scopes = OperatorScopeCatalog.CollectRecognizedScopes(request.Principal);
        return OperatorScopeCatalog.PermitsOperation(scopes, requirements.RequiredOperation);
    }

    public static async Task<bool> IsAuthorizedForAnyLoadModeAsync(
        HttpContext transportContext,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transportContext);
        ArgumentNullException.ThrowIfNull(principal);

        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                transportContext,
                principal,
                OperationSideEffectClass.CreatesMetadata,
                cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (!OperatorScopeCatalog.IsScopeGoverned(principal))
        {
            return true;
        }

        var scopes = OperatorScopeCatalog.CollectRecognizedScopes(principal);
        return OperatorScopeCatalog.PermitsOperation(scopes, OperatorOperation.Create)
            || OperatorScopeCatalog.PermitsOperation(scopes, OperatorOperation.Update)
            || OperatorScopeCatalog.PermitsOperation(scopes, OperatorOperation.Delete);
    }

    private readonly record struct LoadModeRequirements(
        OperationSideEffectClass SideEffect,
        OperatorOperation RequiredOperation);

    private static LoadModeRequirements? ResolveRequirements(ImportLoadMode loadMode) => loadMode switch
    {
        ImportLoadMode.CreateOnly or ImportLoadMode.CreateValidated
            => new(OperationSideEffectClass.CreatesMetadata, OperatorOperation.Create),
        ImportLoadMode.Append
            => new(OperationSideEffectClass.MutatesData, OperatorOperation.Update),
        ImportLoadMode.Replace
            => new(OperationSideEffectClass.DestroysState, OperatorOperation.Delete),
        _ => null,
    };
}
