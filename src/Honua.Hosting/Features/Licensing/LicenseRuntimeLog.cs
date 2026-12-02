// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Domain;

namespace Honua.Infrastructure.Licensing;

internal static partial class LicenseRuntimeLog
{
    [LoggerMessage(10016, LogLevel.Error, "A license cancellation callback failed; operation tokens remain cancelled.")]
    public static partial void CancellationCallbackFailed(ILogger logger);

    [LoggerMessage(10017, LogLevel.Warning, "License re-validation failed; retrying in one minute. reason={Reason}")]
    public static partial void RevalidationFailed(ILogger logger, string reason);

    [LoggerMessage(10015, LogLevel.Warning,
        "License expiry warning: {Days}-day threshold; expiresAt={ExpiresAt}. Renew the license or complete backup/export before expiry. Paid operations, including reads and exports, stop at expiry; in-flight jobs fail with reason 'license expired'.")]
    public static partial void ExpiryWarning(ILogger logger, int days, DateTimeOffset expiresAt);

    [LoggerMessage(
        EventId = 10000,
        Level = LogLevel.Information,
        Message = "No license path configured.")]
    public static partial void NoLicensePathConfigured(ILogger logger);

    [LoggerMessage(
        EventId = 10001,
        Level = LogLevel.Warning,
        Message = "Configured license file is missing. licensePath={LicensePath}")]
    public static partial void LicenseFileMissing(ILogger logger, string licensePath);

    [LoggerMessage(
        EventId = 10002,
        Level = LogLevel.Warning,
        Message = "License file is malformed. reason={Reason}")]
    public static partial void LicenseMalformed(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 10003,
        Level = LogLevel.Warning,
        Message = "License references an unknown signing key. keyId={KeyId}")]
    public static partial void UnknownKey(ILogger logger, string keyId);

    [LoggerMessage(
        EventId = 10004,
        Level = LogLevel.Warning,
        Message = "License signature validation failed. keyId={KeyId}")]
    public static partial void InvalidSignature(ILogger logger, string keyId);

    [LoggerMessage(
        EventId = 10005,
        Level = LogLevel.Warning,
        Message = "License is expired. licenseId={LicenseId} expiresAt={ExpiresAt}")]
    public static partial void LicenseExpired(ILogger logger, string? licenseId, DateTimeOffset? expiresAt);

    [LoggerMessage(
        EventId = 10006,
        Level = LogLevel.Information,
        Message = "License loaded successfully. licenseId={LicenseId} edition={Edition} keyId={KeyId} expiresAt={ExpiresAt} activeEntitlementCount={ActiveEntitlementCount}")]
    public static partial void LicenseLoaded(
        ILogger logger,
        string? licenseId,
        HonuaEdition edition,
        string keyId,
        DateTimeOffset? expiresAt,
        int activeEntitlementCount);

    [LoggerMessage(
        EventId = 10007,
        Level = LogLevel.Warning,
        Message = "License upload rejected. reason={Reason}")]
    public static partial void LicenseUploadRejected(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 10008,
        Level = LogLevel.Error,
        Message = "License upload could not be saved.")]
    public static partial void LicenseUploadSaveFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 10009,
        Level = LogLevel.Warning,
        Message = "Entitlement denied. entitlementKey={EntitlementKey} featureName={FeatureName} edition={Edition} validationState={ValidationState}")]
    public static partial void EntitlementDenied(
        ILogger logger,
        string entitlementKey,
        string featureName,
        HonuaEdition edition,
        LicenseValidationState validationState);

    [LoggerMessage(
        EventId = 10010,
        Level = LogLevel.Warning,
        Message = "Licensing:LicenseContentSecretRef is set but no license secret resolver is registered.")]
    public static partial void LicenseSecretResolverUnavailable(ILogger logger);

    [LoggerMessage(
        EventId = 10011,
        Level = LogLevel.Warning,
        Message = "Configured Licensing:LicenseContentSecretRef is not supported by the registered license secret resolver.")]
    public static partial void LicenseSecretReferenceUnsupported(ILogger logger);

    [LoggerMessage(
        EventId = 10012,
        Level = LogLevel.Warning,
        Message = "License secret reference resolved to an empty value.")]
    public static partial void LicenseSecretResolutionEmpty(ILogger logger);

    [LoggerMessage(
        EventId = 10013,
        Level = LogLevel.Warning,
        Message = "Failed to resolve license from secret reference. reason={Reason}")]
    public static partial void LicenseSecretResolutionFailed(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 10014,
        Level = LogLevel.Information,
        Message = "License loaded from secret reference.")]
    public static partial void LicenseLoadedFromSecret(ILogger logger);

    [LoggerMessage(
        EventId = 10018,
        Level = LogLevel.Warning,
        Message = "License expiry warning: {Hours}-hour threshold; expiresAt={ExpiresAt}. Renew the license or complete backup/export before expiry. Paid operations, including reads and exports, stop at expiry; in-flight jobs fail with reason 'license expired'.")]
    public static partial void ExpiryWarningHours(ILogger logger, int hours, DateTimeOffset expiresAt);

    [LoggerMessage(
        EventId = 10019,
        Level = LogLevel.Warning,
        Message = "License entered fail-soft grace period. licenseId={LicenseId} reason={Reason} graceDeadline={GraceDeadline} lastVerifiedAt={LastVerifiedAt}")]
    public static partial void EnteredGracePeriod(
        ILogger logger,
        string? licenseId,
        string reason,
        DateTimeOffset graceDeadline,
        DateTimeOffset? lastVerifiedAt);

    [LoggerMessage(
        EventId = 10020,
        Level = LogLevel.Error,
        Message = "License fail-soft grace period expired; blocking paid operations. licenseId={LicenseId} reason={Reason} graceDeadline={GraceDeadline}")]
    public static partial void GracePeriodExpired(
        ILogger logger,
        string? licenseId,
        string reason,
        DateTimeOffset graceDeadline);

    [LoggerMessage(
        EventId = 10021,
        Level = LogLevel.Information,
        Message = "License recovered from fail-soft grace period. licenseId={LicenseId} expiresAt={ExpiresAt}")]
    public static partial void GracePeriodRecovered(ILogger logger, string? licenseId, DateTimeOffset? expiresAt);

    [LoggerMessage(
        EventId = 10022,
        Level = LogLevel.Error,
        Message = "License is revoked and rejected immediately. licenseId={LicenseId}")]
    public static partial void LicenseRevoked(ILogger logger, string? licenseId);

    [LoggerMessage(
        EventId = 10023,
        Level = LogLevel.Warning,
        Message = "Admitting request during license fail-soft grace period. path={Path} graceDeadline={GraceDeadline}")]
    public static partial void GraceRequestAdmitted(ILogger logger, string path, DateTimeOffset? graceDeadline);

    [LoggerMessage(
        EventId = 10024,
        Level = LogLevel.Information,
        Message = "License hot reload triggered. source={Source}")]
    public static partial void LicenseHotReloadTriggered(ILogger logger, string source);

    [LoggerMessage(
        EventId = 10025,
        Level = LogLevel.Warning,
        Message = "License file hot-reload watcher could not be started; periodic re-validation remains active. reason={Reason}")]
    public static partial void LicenseHotReloadWatcherUnavailable(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 10026,
        Level = LogLevel.Warning,
        Message = "Proactive license alert dispatch failed. alertKind={AlertKind} reason={Reason}")]
    public static partial void LicenseAlertDispatchFailed(ILogger logger, string alertKind, string reason);
}
