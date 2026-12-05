// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Domain;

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

        // A successful admin upload is an explicit persisted override. Check it before
        // contacting a secret store, including when subsequent uploads have been disabled.
        if (!string.IsNullOrWhiteSpace(options.LicensePath) &&
            await TryLoadUploadedOverrideAsync(new LicenseLoadContext(options, trigger), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (await TryLoadSecretSourceAsync(new LicenseLoadContext(options, trigger), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.LicenseContent))
        {
            ApplyInlineLicenseContent(options.LicenseContent, new LicenseLoadContext(options, trigger));
            return;
        }

        await LoadFilePathSourceAsync(new LicenseLoadContext(options, trigger), cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryLoadSecretSourceAsync(LicenseLoadContext context, CancellationToken cancellationToken)
    {
        var secretOutcome = await TryResolveLicenseContentSecretAsync(context.Options, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(secretOutcome.Content))
        {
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
        var result = ValidateLicenseData(licenseData, context.Options);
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

    private async Task<SecretResolutionOutcome> TryResolveLicenseContentSecretAsync(
        LicenseOptions options,
        CancellationToken cancellationToken)
    {
        var secretRef = options.LicenseContentSecretRef;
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

            LicenseRuntimeLog.LicenseLoadedFromSecret(_logger);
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
            var inlineResult = ValidateLicenseData(inlineData, context.Options);
            PublishValidatedResult(inlineResult, context.Trigger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PublishMalformedFromException(ex);
        }
    }

    private readonly record struct LicenseLoadContext(LicenseOptions Options, LicenseLoadTrigger Trigger);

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
