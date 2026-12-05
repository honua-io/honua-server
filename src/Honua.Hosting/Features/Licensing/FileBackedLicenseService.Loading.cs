// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Signing;

namespace Honua.Infrastructure.Licensing;

internal sealed partial class FileBackedLicenseService
{
    private async Task LoadConfiguredLicenseAsync(LicenseLoadTrigger trigger, CancellationToken cancellationToken)
    {
        var options = CurrentOptions;
        if (options.Edition == HonuaEdition.Community)
        {
            PublishCommunity(LicenseValidationState.NoLicenseConfigured, isValid: true, payload: null, keyId: null);
            return;
        }

        var trust = await ResolveTrustedKeysAsync(options, cancellationToken).ConfigureAwait(false);
        if (trust.Keys is null)
        {
            if (!trust.Transient || !TryHandleRevalidationFault(trigger, trust.Reason!))
            {
                PublishValidatedResult(CreateInvalidResult(LicenseValidationState.Malformed, trust.Reason!, null, null), trigger);
            }
            return;
        }

        var context = new LicenseLoadContext(options, trigger, trust.Keys);

        // A successful admin upload is an explicit persisted override. Check it before
        // contacting an envelope secret store, including when subsequent uploads have been disabled.
        if (!string.IsNullOrWhiteSpace(options.LicensePath) &&
            await TryLoadUploadedOverrideAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (await TryLoadSecretSourceAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.LicenseContent))
        {
            ApplyInlineLicenseContent(options.LicenseContent, context);
            return;
        }

        await LoadFilePathSourceAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryLoadSecretSourceAsync(LicenseLoadContext context, CancellationToken cancellationToken)
    {
        var secretOutcome = await TryResolveSecretAsync(context.Options.LicenseContentSecretRef, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(secretOutcome.Content))
        {
            LicenseRuntimeLog.LicenseLoadedFromSecret(_logger);
            ApplyInlineLicenseContent(secretOutcome.Content, context);
            return true;
        }

        return secretOutcome.Status == SecretResolutionStatus.TransientFailure &&
            string.IsNullOrWhiteSpace(context.Options.LicenseContent) &&
            string.IsNullOrWhiteSpace(context.Options.LicensePath) &&
            TryHandleRevalidationFault(context.Trigger, secretOutcome.FailureReason ?? "secret-resolution-failed");
    }

    private async Task LoadFilePathSourceAsync(LicenseLoadContext context, CancellationToken cancellationToken)
    {
        var path = context.Options.LicensePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            PublishCommunity(LicenseValidationState.NoLicenseConfigured, isValid: true, payload: null, keyId: null);
            LicenseRuntimeLog.NoLicensePathConfigured(_logger);
            return;
        }

        if (!File.Exists(path))
        {
            if (TryHandleRevalidationFault(context.Trigger, "license-file-missing"))
            {
                return;
            }

            PublishCommunity(LicenseValidationState.MissingFile, isValid: false, payload: null, keyId: null);
            LicenseRuntimeLog.LicenseFileMissing(_logger, path);
            return;
        }

        await ReadConfiguredLicenseFileAsync(path, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadConfiguredLicenseFileAsync(
        string path,
        LicenseLoadContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReadAndPublishLicenseFileAsync(path, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (TryHandleRevalidationFault(context.Trigger, "license-file-io-error"))
            {
                return;
            }

            PublishMalformedFromException(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PublishMalformedFromException(ex);
        }
    }

    private async Task<bool> TryLoadUploadedOverrideAsync(
        LicenseLoadContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReadAndPublishLicenseFileAsync(context.Options.LicensePath + ".uploaded", context, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (TryHandleRevalidationFault(context.Trigger, "license-upload-io-error"))
            {
                return true;
            }

            PublishMalformedOverride(ex);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PublishMalformedOverride(ex);
            return true;
        }
    }

    private void PublishMalformedOverride(Exception ex)
    {
        // An unreadable/malformed override must not silently resurrect a stale source.
        PublishCommunity(LicenseValidationState.Malformed, isValid: false, payload: null, keyId: null);
        LicenseRuntimeLog.LicenseMalformed(_logger, ex.GetType().Name);
    }

    private async Task ReadAndPublishLicenseFileAsync(
        string path,
        LicenseLoadContext context,
        CancellationToken cancellationToken)
    {
        await using var licenseStream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var licenseData = await ReadBoundedLicenseDataAsync(licenseStream, cancellationToken).ConfigureAwait(false);
        var result = ValidateLicenseData(licenseData, context.Options, context.TrustedKeys);
        PublishValidatedResult(result, context.Trigger);
    }

    private void PublishValidatedResult(LicenseValidationResult result, LicenseLoadTrigger trigger)
    {
        if (result.FailureKind == LicenseValidationFailureKind.MinorClockSkew &&
            TryHandleRevalidationFault(trigger, "clock-skew"))
        {
            return;
        }

        PublishSnapshot(result.Snapshot);
        LogValidationResult(result);
    }

    private bool TryHandleRevalidationFault(LicenseLoadTrigger trigger, string reason)
    {
        if (trigger != LicenseLoadTrigger.Revalidation)
        {
            return false;
        }

        var disposition = HandleTransientRevalidationFault(reason);
        return disposition is GraceFaultDisposition.EnteredOrMaintained or GraceFaultDisposition.GraceExhausted;
    }

    private void PublishMalformedFromException(Exception ex)
    {
        var snapshot = CreateCommunitySnapshot(
            LicenseValidationState.Malformed,
            isValid: false,
            NextSnapshotVersion(),
            payload: null,
            keyId: null);
        PublishSnapshot(snapshot);
        LicenseRuntimeLog.LicenseMalformed(_logger, ex.GetType().Name);
    }

    private async Task<TrustedKeyResolution> ResolveTrustedKeysAsync(LicenseOptions options, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.TrustedKeysSecretRef))
        {
            return new(options.TrustedKeys, null);
        }

        var secret = await TryResolveSecretAsync(options.TrustedKeysSecretRef, cancellationToken).ConfigureAwait(false);
        if (secret.Content is not { } content)
        {
            return new(null, "trust-map-secret-unavailable", secret.Status == SecretResolutionStatus.TransientFailure);
        }

        return ParseTrustedKeys(content, options.TrustedKeys);
    }

    private static TrustedKeyResolution ParseTrustedKeys(string content, Dictionary<string, string> inlineKeys)
    {
        const int maximumKeys = 16;
        const int maximumKeyIdLength = 128;
        if (content.Length > MaxLicenseFileBytes || Encoding.UTF8.GetByteCount(content) > MaxLicenseFileBytes)
        {
            return new(null, "trust-map-size");
        }

        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(null, "trust-map-invalid");
            }

            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in inlineKeys)
            {
                if (!keys.TryAdd(key, value))
                {
                    return new(null, "trust-map-duplicate-key");
                }
            }

            var count = 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (++count > maximumKeys || property.Name.Length > maximumKeyIdLength ||
                    string.IsNullOrWhiteSpace(property.Name) || property.Name != property.Name.Trim() ||
                    property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } value ||
                    !TryDecodeKey(value, out var publicKey) || publicKey.Length != MlDsa65.PublicKeySize)
                {
                    return new(null, "trust-map-invalid");
                }

                if (!keys.TryAdd(property.Name, value))
                {
                    return new(null, "trust-map-duplicate-key");
                }
            }

            return count == 0 ? new(null, "trust-map-invalid") : new(keys, null);
        }
        catch (JsonException)
        {
            return new(null, "trust-map-invalid");
        }
    }

    private async Task<SecretResolutionOutcome> TryResolveSecretAsync(string? secretRef, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return SecretResolutionOutcome.NotConfigured;
        }

        if (_secretResolvers.Count == 0)
        {
            LicenseRuntimeLog.LicenseSecretResolverUnavailable(_logger);
            return SecretResolutionOutcome.Unsupported;
        }

        var resolver = _secretResolvers.FirstOrDefault(candidate => candidate.CanResolve(secretRef));
        if (resolver is null)
        {
            LicenseRuntimeLog.LicenseSecretReferenceUnsupported(_logger);
            return SecretResolutionOutcome.Unsupported;
        }

        return await ResolveSecretWithFaultHandlingAsync(resolver, secretRef, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SecretResolutionOutcome> ResolveSecretWithFaultHandlingAsync(
        ILicenseContentSecretResolver resolver,
        string secretRef,
        CancellationToken cancellationToken)
    {
        try
        {
            var content = await resolver.ResolveLicenseContentAsync(secretRef, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
            {
                LicenseRuntimeLog.LicenseSecretResolutionEmpty(_logger);
                return SecretResolutionOutcome.TransientFailure("secret-resolution-empty");
            }

            return SecretResolutionOutcome.Resolved(content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicenseRuntimeLog.LicenseSecretResolutionFailed(_logger, ex.GetType().Name);
            return SecretResolutionOutcome.TransientFailure("secret-resolution-failed");
        }
    }

    private void ApplyInlineLicenseContent(string licenseContent, LicenseLoadContext context)
    {
        try
        {
            var inlineData = System.Text.Encoding.UTF8.GetBytes(licenseContent);
            var inlineResult = ValidateLicenseData(inlineData, context.Options, context.TrustedKeys);
            PublishValidatedResult(inlineResult, context.Trigger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PublishMalformedFromException(ex);
        }
    }

    private readonly record struct LicenseLoadContext(
        LicenseOptions Options, LicenseLoadTrigger Trigger, IReadOnlyDictionary<string, string> TrustedKeys);

    private readonly record struct TrustedKeyResolution(
        IReadOnlyDictionary<string, string>? Keys, string? Reason, bool Transient = false);

    private enum SecretResolutionStatus
    {
        NotConfigured = 0,
        Unsupported = 1,
        Resolved = 2,
        TransientFailure = 3,
    }

    private readonly record struct SecretResolutionOutcome(
        SecretResolutionStatus Status,
        string? Content,
        string? FailureReason)
    {
        public static SecretResolutionOutcome NotConfigured => new(SecretResolutionStatus.NotConfigured, null, null);

        public static SecretResolutionOutcome Unsupported => new(SecretResolutionStatus.Unsupported, null, null);

        public static SecretResolutionOutcome Resolved(string content) => new(SecretResolutionStatus.Resolved, content, null);

        public static SecretResolutionOutcome TransientFailure(string reason) => new(SecretResolutionStatus.TransientFailure, null, reason);
    }
}
