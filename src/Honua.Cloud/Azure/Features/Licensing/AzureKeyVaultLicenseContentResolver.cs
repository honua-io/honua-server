// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using Azure;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Secrets;
using Honua.ControlPlane;
using Honua.Infrastructure.Licensing;
using Microsoft.Extensions.Logging;

// NOTE: namespace deliberately omits the "Azure" segment (it uses Honua.Licensing, not
// Honua.Cloud.Azure.Features.Licensing) to match the existing Honua.Azure convention (Honua.Alerts,
// Honua.FileStorage, Honua.ControlPlane). A Honua.Azure namespace would shadow the global Azure
// SDK namespace for callers that reference Azure.* by its fully-qualified name.
namespace Honua.Licensing;

internal sealed class AzureKeyVaultLicenseContentResolver : ILicenseContentSecretResolver
{
    private const string KeyVaultPrefix = "azure:keyvault:";

    // Public and sovereign Azure Key Vault / Managed HSM host suffixes.
    // Restricting vault URIs to these suffixes prevents SSRF and stops the Key Vault OAuth2
    // challenge flow from sending a managed-identity bearer token to an arbitrary host.
    private static readonly string[] AllowedHostSuffixes =
    [
        ".vault.azure.net",
        ".vault.usgovcloudapi.net",
        ".vault.azure.cn",
        ".vault.microsoftazure.de",
        ".managedhsm.azure.net",
        ".managedhsm.usgovcloudapi.net",
        ".managedhsm.azure.cn",
    ];

    private static readonly SocketsHttpHandler SharedHandler = CreateTransportHandler();
    private static readonly HttpClient SharedHttpClient = new(SharedHandler)
    {
        Timeout = TimeSpan.FromSeconds(30),
    };
    private static readonly HttpClientTransport SharedTransport = new(SharedHttpClient);

    private readonly ConcurrentDictionary<string, SecretClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<Uri, SecretClient> _clientFactory;
    private readonly ILogger<AzureKeyVaultLicenseContentResolver> _logger;

    public AzureKeyVaultLicenseContentResolver(ILogger<AzureKeyVaultLicenseContentResolver> logger)
        : this(logger, clientFactory: null)
    {
    }

    internal AzureKeyVaultLicenseContentResolver(
        ILogger<AzureKeyVaultLicenseContentResolver> logger,
        Func<Uri, SecretClient>? clientFactory)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clientFactory = clientFactory ?? CreateDefaultClient;
    }

    public bool CanResolve(string? secretReference)
        => TryParseReference(secretReference, out _, out _, out _);

    public async Task<string?> ResolveLicenseContentAsync(
        string secretReference,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseReference(secretReference, out var vaultUri, out var secretName, out var secretVersion))
        {
            return null;
        }

        try
        {
            var client = _clients.GetOrAdd(vaultUri.AbsoluteUri, _ => _clientFactory(vaultUri));
            Response<KeyVaultSecret> response = await client
                .GetSecretAsync(secretName, secretVersion, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var value = response.Value?.Value;
            if (string.IsNullOrWhiteSpace(value))
            {
                AzureLicenseLog.SecretEmpty(_logger);
                return null;
            }

            return value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail safe: the license pipeline rejects paid-tier startup when the secret cannot be
            // fetched (missing RBAC grant, wrong vault, deleted secret, unreachable endpoint, etc.).
            AzureLicenseLog.SecretFetchFailed(_logger, ex.GetType().Name);
            return null;
        }
    }

    internal static SocketsHttpHandler CreateTransportHandler()
        => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

    internal static SecretClientOptions CreateClientOptions(HttpClientTransport? transport = null)
        => new()
        {
            Transport = transport ?? SharedTransport,
        };

    private static SecretClient CreateDefaultClient(Uri vaultUri)
        => new(vaultUri, AzureControlPlaneCredential.SharedDefault, CreateClientOptions());

    // The vault endpoint is taken from the URI authority, because splitting on the last slash folds the secrets segment into the base and every fetch fails.
    private static bool TryParseReference(
        string? secretReference,
        out Uri vaultUri,
        out string secretName,
        out string? secretVersion)
    {
        vaultUri = null!;
        secretName = string.Empty;
        secretVersion = null;

        if (string.IsNullOrWhiteSpace(secretReference) ||
            !secretReference.StartsWith(KeyVaultPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = secretReference[KeyVaultPrefix.Length..].Trim();
        if (remainder.Length == 0 ||
            !Uri.TryCreate(remainder, UriKind.Absolute, out var parsedUri) ||
            !IsAllowedVaultUri(parsedUri))
        {
            return false;
        }

        // Vault endpoint = canonical https://<vault>.<suffix>/ authority only. The secret
        // name and optional version come from the path segments, NOT from a trailing-slash split.
        var vaultEndpoint = new Uri($"https://{parsedUri.IdnHost.ToLowerInvariant()}/", UriKind.Absolute);
        var segments = parsedUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Canonical identifier: /secrets/<name>[/<version>]
        if (segments.Length is 2 or 3 &&
            string.Equals(segments[0], "secrets", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsValidPathSegment(segments[1]))
            {
                return false;
            }

            if (segments.Length == 3 && !IsValidPathSegment(segments[2]))
            {
                return false;
            }

            vaultUri = vaultEndpoint;
            secretName = segments[1];
            secretVersion = segments.Length == 3 ? segments[2] : null;
            return true;
        }

        // Shorthand: https://<vault>.vault.azure.net/<secret>
        if (segments.Length == 1 && IsValidPathSegment(segments[0]))
        {
            vaultUri = vaultEndpoint;
            secretName = segments[0];
            return true;
        }

        return false;
    }

    private static bool IsAllowedVaultUri(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }

        var host = uri.IdnHost;
        if (string.IsNullOrEmpty(host) || host.EndsWith('.') || IPAddress.TryParse(host, out _))
        {
            return false;
        }

        foreach (var suffix in AllowedHostSuffixes)
        {
            if (host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return IsValidVaultLabel(host.AsSpan(0, host.Length - suffix.Length));
            }
        }

        return false;
    }

    private static bool IsValidVaultLabel(ReadOnlySpan<char> label)
    {
        if (label.IsEmpty || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (var ch in label)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidPathSegment(string segment)
        => !string.IsNullOrWhiteSpace(segment)
            && !string.Equals(segment, ".", StringComparison.Ordinal)
            && !string.Equals(segment, "..", StringComparison.Ordinal);
}
