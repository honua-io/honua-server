// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Models;
using Grpc.Core;

namespace Honua.Infrastructure.Licensing;

internal static class LicenseGate
{
    internal static IResult? RequireEntitlement(
        HttpContext context,
        string entitlementKey,
        string featureName,
        ILogger? logger = null)
    {
        var decision = CheckEntitlement(context.RequestServices, entitlementKey);
        if (decision.IsActive)
        {
            return null;
        }

        if (logger is not null)
        {
            LicenseRuntimeLog.EntitlementDenied(
                logger,
                entitlementKey,
                featureName,
                decision.Edition,
                decision.ValidationState);
        }

        return StandardErrorHelpers.CreatePaymentRequired(
            context,
            decision.UpgradeMessage,
            [$"entitlement: {entitlementKey}"]);
    }

    internal static bool IsEntitlementActive(IServiceProvider services, string entitlementKey)
        => CheckEntitlement(services, entitlementKey).IsActive;

    internal static bool HasActiveEdition(IServiceProvider services, HonuaEdition requiredEdition)
    {
        var entitlementService = services.GetService<ILicenseEntitlementService>();
        if (entitlementService is not null)
        {
            var snapshot = entitlementService.GetSnapshot();
            return snapshot.Mode == LicenseMode.Disabled
                || (snapshot.Edition >= requiredEdition && snapshot.ValidationState == LicenseValidationState.Valid);
        }

        var statusProvider = services.GetService<ILicenseStatusProvider>();
        if (statusProvider is not null)
        {
            var status = statusProvider.GetCurrentStatus();
            return status.Mode == LicenseMode.Disabled
                || (status.Edition >= requiredEdition && status.IsValid);
        }

        return false;
    }

    // Delegates through CheckEntitlement so ValidationState guards and routed-experimental
    // edition grants match IsEntitlementActive and RequireEntitlement consistently.
    internal static bool HasLiveEntitlement(IServiceProvider services, string entitlementKey)
        => CheckEntitlement(services, entitlementKey).IsActive;

    internal static LicenseEntitlementDecision CheckEntitlement(
        IServiceProvider services,
        string entitlementKey)
    {
        if (services.GetService<ILicenseEntitlementService>() is { } entitlementService)
        {
            return CheckEntitlement(entitlementService, entitlementKey);
        }

        var statusProvider = services.GetService<ILicenseStatusProvider>();
        if (statusProvider is null)
        {
            return new LicenseEntitlementDecision(
                entitlementKey,
                false,
                HonuaEdition.Community,
                LicenseValidationState.NoLicenseConfigured,
                null,
                $"Entitlement '{entitlementKey}' is not active.");
        }

        var status = statusProvider.GetCurrentStatus();
        var capability = FindCapability(entitlementKey);
        var requiredEdition = capability?.Edition;
        var active = (status.Edition == HonuaEdition.Community || status.IsValid) && (status.Entitlements?.Any(
                entitlement => entitlement.IsActive &&
                    string.Equals(entitlement.Key, entitlementKey, StringComparison.OrdinalIgnoreCase)) == true ||
            (requiredEdition.HasValue && status.Edition >= requiredEdition.Value));

        var featureName = capability?.DisplayName ?? entitlementKey;
        var upgradeMessage = active
            ? string.Empty
            : $"{featureName} requires an active {requiredEdition?.ToString() ?? "paid"} entitlement. " +
                $"Current edition is {status.Edition}; install a license that includes '{entitlementKey}'.";

        return new LicenseEntitlementDecision(
            entitlementKey,
            active,
            status.Edition,
            status.ValidationState,
            requiredEdition,
            upgradeMessage);
    }

    internal static LicenseEntitlementDecision CheckEntitlement(
        ILicenseEntitlementService entitlementService,
        string entitlementKey)
    {
        var decision = entitlementService.CheckEntitlement(entitlementKey);
        if (decision is null)
        {
            return CheckSnapshotEntitlement(entitlementService.GetSnapshot(), entitlementKey);
        }

        if (decision.Mode != LicenseMode.Disabled &&
            decision.Edition > HonuaEdition.Community && decision.ValidationState != LicenseValidationState.Valid)
        {
            return decision with { IsActive = false, UpgradeMessage = "A valid paid license is required. Renew the configured license." };
        }

        if (decision.IsActive ||
            FindCapability(entitlementKey) is not { } capability ||
            !CapabilityKeyCatalog.RoutedExperimentalKeys.Contains(capability))
        {
            return decision;
        }

        if (decision.Edition < capability.Edition)
        {
            return decision with { RequiredEdition = capability.Edition };
        }

        // Routed experimental capabilities live in CapabilityKeyCatalog rather than FeatureCatalog.
        // Only routed-experimental keys get this edition fallback; FeatureCatalog-derived keys remain
        // entitlement-strict so an entitlement gate never widens into an edition gate.
        return decision with
        {
            IsActive = true,
            RequiredEdition = capability.Edition,
            UpgradeMessage = string.Empty,
        };
    }

    private static LicenseEntitlementDecision CheckSnapshotEntitlement(
        LicenseSnapshot? snapshot,
        string entitlementKey)
    {
        if (snapshot is null)
        {
            return new LicenseEntitlementDecision(
                entitlementKey, false, HonuaEdition.Community, LicenseValidationState.NoLicenseConfigured, null,
                $"Entitlement '{entitlementKey}' is not active.");
        }

        var capability = FindCapability(entitlementKey);
        var requiredEdition = capability?.Edition;
        if (snapshot.Mode != LicenseMode.Disabled &&
            snapshot.Edition > HonuaEdition.Community &&
            snapshot.ValidationState != LicenseValidationState.Valid)
        {
            return new LicenseEntitlementDecision(
                entitlementKey, false, snapshot.Edition, snapshot.ValidationState, requiredEdition,
                "A valid paid license is required. Renew the configured license.")
            {
                Mode = snapshot.Mode,
            };
        }

        var active = snapshot.ActiveEntitlementKeys.Contains(entitlementKey)
            || (capability is not null
                && CapabilityKeyCatalog.RoutedExperimentalKeys.Contains(capability)
                && snapshot.Edition >= capability.Edition);
        return new LicenseEntitlementDecision(
            entitlementKey, active, snapshot.Edition, snapshot.ValidationState, requiredEdition,
            active ? string.Empty : $"Entitlement '{entitlementKey}' is not active.")
        {
            Mode = snapshot.Mode,
        };
    }

    private static CapabilityKeyDefinition? FindCapability(string entitlementKey)
        => CapabilityKeyCatalog.All.FirstOrDefault(
            item => string.Equals(item.Key, entitlementKey, StringComparison.OrdinalIgnoreCase));

    internal static RpcException CreateFailedPreconditionRpcException(
        IServiceProvider services,
        string entitlementKey)
    {
        var decision = CheckEntitlement(services, entitlementKey);
        return new RpcException(new Status(StatusCode.FailedPrecondition, decision.UpgradeMessage));
    }
}
