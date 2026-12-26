// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Configuration;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Migration;

internal readonly record struct GeoservicesSecretScope(string JobId, string? PrincipalId, string? TenantId);

internal static class GeoservicesCredentialResolution
{
    internal const string ImportOperationId = "migration.geoservices.import";
    internal const string AccessTokenSecretName = "accessToken";
    internal const string PasswordSecretName = "password";

    private static readonly TimeSpan QueuedCredentialTtl = TimeSpan.FromHours(1);

    private enum CredentialValidationPolicy
    {
        Discovery,
        QueuedWithSecretStore,
        QueuedReferencesOnly
    }

    public static string? ValidateDiscoveryCredentialRequest(
        GeoservicesCredentialDescriptor? credentials,
        IServiceProvider serviceProvider)
        => ValidateCredentialRequest(credentials, serviceProvider, CredentialValidationPolicy.Discovery);

    public static string? ValidateQueuedCredentialRequest(
        GeoservicesCredentialDescriptor? credentials,
        IServiceProvider serviceProvider)
        => ValidateCredentialRequest(
            credentials,
            serviceProvider,
            HasAvailableSecretStore(serviceProvider)
                ? CredentialValidationPolicy.QueuedWithSecretStore
                : CredentialValidationPolicy.QueuedReferencesOnly);

    private static string? ValidateCredentialRequest(
        GeoservicesCredentialDescriptor? credentials,
        IServiceProvider serviceProvider,
        CredentialValidationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (credentials == null)
        {
            return null;
        }

        if (credentials.HasOperationSecretReference)
        {
            return "Internal operation secret references cannot be supplied directly.";
        }

        var mode = credentials.GetNormalizedMode();
        if (!IsKnownExplicitMode(credentials.Mode, mode))
        {
            return "GeoServices credential mode must be token, oauth, basic, or arcgis-token.";
        }

        if (!credentials.HasCredentialMaterial && mode == GeoservicesAuthenticationModes.Anonymous)
        {
            return null;
        }

        if (ValidateConflictingSecretInputs(credentials) is { } conflictError)
        {
            return conflictError;
        }

        if (credentials.HasPlaintextSecret && policy == CredentialValidationPolicy.QueuedReferencesOnly)
        {
            return "GeoServices credential secrets must be provided as secret references for queued imports.";
        }

        return ValidateModeRequirements(credentials, mode, policy)
            ?? RequestSecretReferenceValidation.Validate(
                serviceProvider, credentials.AccessTokenSecretReference, "AccessTokenSecretReference")
            ?? RequestSecretReferenceValidation.Validate(
                serviceProvider, credentials.PasswordSecretReference, "PasswordSecretReference");
    }

    private static string? ValidateConflictingSecretInputs(GeoservicesCredentialDescriptor credentials)
    {
        if (!string.IsNullOrWhiteSpace(credentials.AccessToken) &&
            !string.IsNullOrWhiteSpace(credentials.AccessTokenSecretReference))
        {
            return "Provide either accessToken or accessTokenSecretReference, not both.";
        }

        if (!string.IsNullOrWhiteSpace(credentials.Password) &&
            !string.IsNullOrWhiteSpace(credentials.PasswordSecretReference))
        {
            return "Provide either password or passwordSecretReference, not both.";
        }

        return null;
    }

    private static string? ValidateModeRequirements(
        GeoservicesCredentialDescriptor credentials,
        string mode,
        CredentialValidationPolicy policy)
    {
        switch (mode)
        {
            case GeoservicesAuthenticationModes.Token:
            case GeoservicesAuthenticationModes.OAuth:
                return ValidateTokenModeRequirements(credentials, policy);

            case GeoservicesAuthenticationModes.Basic:
            case GeoservicesAuthenticationModes.GeneratedToken:
                return ValidatePasswordModeRequirements(credentials, mode, policy);

            case GeoservicesAuthenticationModes.Anonymous:
                return "Anonymous GeoServices credentials must not include credential material.";

            default:
                return "GeoServices credential mode must be token, oauth, basic, or arcgis-token.";
        }
    }

    private static string? ValidateTokenModeRequirements(
        GeoservicesCredentialDescriptor credentials,
        CredentialValidationPolicy policy)
    {
        if (policy == CredentialValidationPolicy.QueuedReferencesOnly &&
            string.IsNullOrWhiteSpace(credentials.AccessTokenSecretReference))
        {
            return "Token and OAuth GeoServices imports require accessTokenSecretReference.";
        }

        if (string.IsNullOrWhiteSpace(credentials.AccessToken) &&
            string.IsNullOrWhiteSpace(credentials.AccessTokenSecretReference))
        {
            return policy == CredentialValidationPolicy.Discovery
                ? "Token and OAuth GeoServices discovery requires accessToken or accessTokenSecretReference."
                : "Token and OAuth GeoServices imports require accessToken or accessTokenSecretReference.";
        }

        return null;
    }

    private static string? ValidatePasswordModeRequirements(
        GeoservicesCredentialDescriptor credentials,
        string mode,
        CredentialValidationPolicy policy)
    {
        var label = mode == GeoservicesAuthenticationModes.GeneratedToken ? "ArcGIS token" : "Basic";
        if (string.IsNullOrWhiteSpace(credentials.Username))
        {
            return $"{label} GeoServices credentials require username.";
        }

        if (policy == CredentialValidationPolicy.QueuedReferencesOnly &&
            string.IsNullOrWhiteSpace(credentials.PasswordSecretReference))
        {
            return $"{label} GeoServices imports require username and passwordSecretReference.";
        }

        if (string.IsNullOrWhiteSpace(credentials.Password) &&
            string.IsNullOrWhiteSpace(credentials.PasswordSecretReference))
        {
            return policy == CredentialValidationPolicy.Discovery
                ? $"{label} GeoServices discovery requires password or passwordSecretReference."
                : $"{label} GeoServices imports require password or passwordSecretReference.";
        }

        return null;
    }

    public static GeoservicesCredentialDescriptor? ProtectInlineSecretsForJob(
        GeoservicesCredentialDescriptor? credentials,
        GeoservicesSecretScope scope,
        IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (credentials is null || !credentials.HasPlaintextSecret)
        {
            return credentials;
        }

        var store = serviceProvider.GetService<IOperationSecretStore>();
        if (store is null || !store.IsAvailable)
        {
            throw new InvalidOperationException(
                "Inline GeoServices credentials cannot be queued because the operation secret store is unavailable.");
        }

        var (accessTokenSecretId, passwordSecretId) = StoreInlineSecrets(store, CreateBinding(scope), credentials);
        return credentials with
        {
            AccessToken = null,
            Password = null,
            AccessTokenOperationSecretId = accessTokenSecretId,
            PasswordOperationSecretId = passwordSecretId,
            SecretPrincipalId = scope.PrincipalId
        };
    }

    private static (string? AccessTokenSecretId, string? PasswordSecretId) StoreInlineSecrets(
        IOperationSecretStore store,
        OperationSecretBinding binding,
        GeoservicesCredentialDescriptor credentials)
    {
        string? accessTokenSecretId = null;
        string? passwordSecretId = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(credentials.AccessToken))
            {
                accessTokenSecretId = store
                    .Store(binding, AccessTokenSecretName, credentials.AccessToken, QueuedCredentialTtl)
                    .ReferenceId;
            }

            if (!string.IsNullOrWhiteSpace(credentials.Password))
            {
                passwordSecretId = store
                    .Store(binding, PasswordSecretName, credentials.Password, QueuedCredentialTtl)
                    .ReferenceId;
            }

            return (accessTokenSecretId, passwordSecretId);
        }
        catch
        {
            TryConsumeSecret(store, binding, new OperationSecretReference { ReferenceId = accessTokenSecretId ?? string.Empty, Name = AccessTokenSecretName });
            TryConsumeSecret(store, binding, new OperationSecretReference { ReferenceId = passwordSecretId ?? string.Empty, Name = PasswordSecretName });
            throw;
        }
    }

    public static void TryScrubQueuedSecrets(
        GeoservicesCredentialDescriptor? credentials,
        GeoservicesSecretScope scope,
        IServiceProvider serviceProvider)
    {
        if (credentials is null || !credentials.HasOperationSecretReference)
        {
            return;
        }

        var store = serviceProvider.GetService<IOperationSecretStore>();
        if (store is null || !store.IsAvailable)
        {
            return;
        }

        var binding = CreateBinding(scope with { PrincipalId = credentials.SecretPrincipalId ?? scope.PrincipalId });
        if (!string.IsNullOrWhiteSpace(credentials.AccessTokenOperationSecretId))
        {
            TryConsumeSecret(store, binding, new OperationSecretReference { ReferenceId = credentials.AccessTokenOperationSecretId, Name = AccessTokenSecretName });
        }

        if (!string.IsNullOrWhiteSpace(credentials.PasswordOperationSecretId))
        {
            TryConsumeSecret(store, binding, new OperationSecretReference { ReferenceId = credentials.PasswordOperationSecretId, Name = PasswordSecretName });
        }
    }

    private static bool HasAvailableSecretStore(IServiceProvider serviceProvider)
        => serviceProvider.GetService<IOperationSecretStore>() is { IsAvailable: true };

    private static OperationSecretBinding CreateBinding(GeoservicesSecretScope scope)
        => new(scope.JobId, ImportOperationId, scope.PrincipalId, scope.TenantId);

    private static void TryConsumeSecret(
        IOperationSecretStore store,
        OperationSecretBinding binding,
        OperationSecretReference reference)
    {
        if (string.IsNullOrWhiteSpace(reference.ReferenceId))
        {
            return;
        }

        try
        {
            _ = store.Consume(reference, binding);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort cleanup of a secret whose job was never queued; TTL sweep covers any remainder.
        }
    }

    private static bool IsKnownExplicitMode(string? requestedMode, string normalizedMode)
    {
        if (string.IsNullOrWhiteSpace(requestedMode))
        {
            return true;
        }

        return normalizedMode != GeoservicesAuthenticationModes.Anonymous ||
               string.Equals(requestedMode.Trim(), GeoservicesAuthenticationModes.Anonymous, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<GeoservicesDiscoveryRequest> ResolveSecretReferencesAsync(
        GeoservicesDiscoveryRequest request,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var credentials = await ResolveSecretReferencesAsync(
            request.Credentials,
            new SecretResolutionContext(serviceProvider, Scope: null, SecretDestinations(request.ServiceUrl, request.Credentials)),
            cancellationToken).ConfigureAwait(false);

        return ReferenceEquals(credentials, request.Credentials)
            ? request
            : request with { Credentials = credentials };
    }

    public static async Task<GeoservicesImportRequest> ResolveSecretReferencesAsync(
        GeoservicesImportRequest request,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        GeoservicesSecretScope? scope = string.IsNullOrWhiteSpace(request.JobId)
            ? null
            : new GeoservicesSecretScope(request.JobId, request.Credentials?.SecretPrincipalId, request.TenantId);
        var credentials = await ResolveSecretReferencesAsync(
            request.Credentials,
            new SecretResolutionContext(serviceProvider, scope, SecretDestinations(request.ServiceUrl, request.Credentials)),
            cancellationToken).ConfigureAwait(false);

        return ReferenceEquals(credentials, request.Credentials)
            ? request
            : request with { Credentials = credentials };
    }

    private readonly record struct SecretResolutionContext(
        IServiceProvider Services, GeoservicesSecretScope? Scope, IReadOnlyList<Uri> SecretDestinations);

    // A generated-token sign-in sends the password to the token URL and the token it returns to the service.
    private static Uri[] SecretDestinations(string serviceUrl, GeoservicesCredentialDescriptor? credentials)
    {
        string?[] urls = credentials?.GetNormalizedMode() == GeoservicesAuthenticationModes.GeneratedToken &&
                         !string.IsNullOrWhiteSpace(credentials.TokenUrl)
            ? [serviceUrl, credentials.TokenUrl]
            : [serviceUrl];
        var destinations = urls
            .Select(static url => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var destination) ? destination : null)
            .OfType<Uri>()
            .ToArray();
        return destinations.Length == urls.Length ? destinations : [];
    }

    private static async Task<GeoservicesCredentialDescriptor?> ResolveSecretReferencesAsync(
        GeoservicesCredentialDescriptor? credentials,
        SecretResolutionContext resolution,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolution.Services);

        if (credentials == null)
        {
            return null;
        }

        var resolvedToken = await ResolveAccessTokenAsync(credentials, resolution, cancellationToken).ConfigureAwait(false);
        var resolvedPassword = await ResolvePasswordAsync(credentials, resolution, cancellationToken).ConfigureAwait(false);
        if (string.Equals(resolvedToken, credentials.AccessToken, StringComparison.Ordinal) &&
            string.Equals(resolvedPassword, credentials.Password, StringComparison.Ordinal) &&
            !credentials.HasOperationSecretReference)
        {
            return credentials;
        }

        return credentials with
        {
            AccessToken = resolvedToken,
            Password = resolvedPassword,
            AccessTokenOperationSecretId = null,
            PasswordOperationSecretId = null,
            ResolvedSecretOrigins = UsesSecretReference(credentials)
                ? resolution.SecretDestinations.Select(RequestSecretDestination.OriginOf).ToArray()
                : []
        };
    }

    private static bool UsesSecretReference(GeoservicesCredentialDescriptor credentials)
        => !string.IsNullOrWhiteSpace(credentials.AccessTokenSecretReference) ||
           !string.IsNullOrWhiteSpace(credentials.PasswordSecretReference);

    private static Task<string?> ResolveAccessTokenAsync(
        GeoservicesCredentialDescriptor credentials,
        SecretResolutionContext resolution,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(credentials.AccessTokenSecretReference))
        {
            return ResolveRequiredSecretAsync(
                resolution.Services,
                new RequiredRequestSecret(credentials.AccessTokenSecretReference, "ArcGIS access token", resolution.SecretDestinations),
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(credentials.AccessTokenOperationSecretId))
        {
            return Task.FromResult<string?>(ReadRequiredOperationSecret(
                resolution,
                new OperationSecretReference { ReferenceId = credentials.AccessTokenOperationSecretId, Name = AccessTokenSecretName }));
        }

        return Task.FromResult(credentials.AccessToken);
    }

    private static Task<string?> ResolvePasswordAsync(
        GeoservicesCredentialDescriptor credentials,
        SecretResolutionContext resolution,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(credentials.PasswordSecretReference))
        {
            return ResolveRequiredSecretAsync(
                resolution.Services,
                new RequiredRequestSecret(credentials.PasswordSecretReference, "ArcGIS password", resolution.SecretDestinations),
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(credentials.PasswordOperationSecretId))
        {
            return Task.FromResult<string?>(ReadRequiredOperationSecret(
                resolution,
                new OperationSecretReference { ReferenceId = credentials.PasswordOperationSecretId, Name = PasswordSecretName }));
        }

        return Task.FromResult(credentials.Password);
    }

    private static string ReadRequiredOperationSecret(
        SecretResolutionContext resolution,
        OperationSecretReference reference)
    {
        var secretLabel = $"operation-secret:{reference.Name}";
        if (resolution.Scope is null || string.IsNullOrWhiteSpace(resolution.Scope.Value.JobId))
        {
            throw new SecretNotFoundException(
                secretLabel,
                "Queued GeoServices import credentials require a job binding.");
        }

        var store = resolution.Services.GetService<IOperationSecretStore>();
        if (store is null || !store.IsAvailable)
        {
            throw new SecretNotFoundException(
                secretLabel,
                "Queued GeoServices import credentials cannot be read because the operation secret store is unavailable.");
        }

        // Read without deleting so another worker can resume after a restart; terminal completion scrubs it.
        var value = store.Read(reference, CreateBinding(resolution.Scope.Value));
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new SecretNotFoundException(
                secretLabel,
                "Queued GeoServices import credentials are no longer available; re-submit the import.");
        }

        return value;
    }

    private static async Task<string?> ResolveRequiredSecretAsync(
        IServiceProvider serviceProvider,
        RequiredRequestSecret secret,
        CancellationToken cancellationToken)
    {
        var resolved = await RequestSecretReferenceValidation
            .ResolveRequiredAsync(serviceProvider, secret, cancellationToken)
            .ConfigureAwait(false);
        return resolved.RevealFor(secret.Destinations[0]);
    }
}
