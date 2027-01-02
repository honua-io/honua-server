// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Security;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Startup;

internal static class StartupConfigurationHelpers
{
    public static bool ConfigureForwardedHeaders(IServiceCollection services, IConfiguration configuration)
    {
        var enabled = configuration.GetValue<bool>("ForwardedHeaders:Enabled");
        if (!enabled)
        {
            return false;
        }

        var knownNetworks = ParseKnownNetworks(configuration);
        var knownProxies = ParseKnownProxies(configuration);
        var protoHeaderName = configuration["ForwardedHeaders:ProtoHeaderName"];

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                                       ForwardedHeaders.XForwardedProto |
                                       ForwardedHeaders.XForwardedHost;
            options.ForwardLimit = configuration.GetValue<int?>("ForwardedHeaders:ForwardLimit") ?? 1;

            // A TLS-terminating edge in front of an HTTP load balancer reports the client scheme in its
            // own header, because the balancer overwrites X-Forwarded-Proto with its own hop's scheme.
            if (!string.IsNullOrWhiteSpace(protoHeaderName))
            {
                options.ForwardedProtoHeaderName = protoHeaderName.Trim();
            }

            foreach (var network in knownNetworks)
            {
                options.KnownIPNetworks.Add(network);
            }

            foreach (var ip in knownProxies)
            {
                options.KnownProxies.Add(ip);
            }
        });

        return true;
    }

    private static List<IPAddress> ParseKnownProxies(IConfiguration configuration)
    {
        var proxies = new List<IPAddress>();
        foreach (var entry in configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (!IPAddress.TryParse(entry.Trim(), out var ip))
            {
                throw new InvalidOperationException(
                    $"ForwardedHeaders:KnownProxies entry '{entry}' is not a valid IP address such as 10.0.0.1.");
            }

            proxies.Add(ip);
        }

        return proxies;
    }

    private static List<System.Net.IPNetwork> ParseKnownNetworks(IConfiguration configuration)
    {
        var networks = new List<System.Net.IPNetwork>();
        foreach (var entry in configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
        {
            if (!System.Net.IPNetwork.TryParse(entry.Trim(), out var network))
            {
                throw new InvalidOperationException(
                    $"ForwardedHeaders:KnownNetworks entry '{entry}' is not a CIDR range such as 10.0.0.0/16.");
            }

            networks.Add(network);
        }

        return networks;
    }

    public static void ResolveEnvironmentSecretReferences(ConfigurationManager configuration)
    {
        ResolveEnvironmentSecretReference(configuration, "ConnectionStrings:DefaultConnection");
        ResolveEnvironmentSecretReference(configuration, "HONUA_ADMIN_PASSWORD");
        ResolveEnvironmentSecretReference(configuration, AuditChainKeyConfigurationKey);
        ResolveEnvironmentSecretReference(configuration, AuditChainPreviousKeyConfigurationKey);
        ResolveEnvironmentSecretReference(configuration, OidcSigningKeyConfigurationKey);
        ResolveEnvironmentSecretReference(configuration, ScimBearerTokenConfigurationKey);
        ResolveEnvironmentSecretReference(configuration, OperatorBearerSigningKeyConfigurationKey);
        ResolveEnvironmentSecretReference(configuration, PortalOAuthJwtSigningKeyConfigurationKey);
    }

    // The audit-chain keys must be resolved before their consumers snapshot them.
    internal const string AuditChainKeyConfigurationKey = "AuditLog:ChainVerification:Key";

    internal const string AuditChainPreviousKeyConfigurationKey = "AuditLog:ChainVerification:PreviousKey";

    internal const string OidcSigningKeyConfigurationKey = "Oidc:TokenValidation:SymmetricSigningKey";

    internal const string ScimBearerTokenConfigurationKey = "Scim:BearerToken";

    internal const string OperatorBearerSigningKeyConfigurationKey = "Authentication:OperatorBearer:SigningKey";

    internal const string PortalOAuthJwtSigningKeyConfigurationKey = "Authentication:PortalToken:OAuth2:Jwt:SigningKey";

    internal static readonly IReadOnlyList<string> SecuritySecretReferenceKeys =
    [
        "HONUA_ADMIN_PASSWORD",
        AuditChainKeyConfigurationKey,
        AuditChainPreviousKeyConfigurationKey,
        OidcSigningKeyConfigurationKey,
        ScimBearerTokenConfigurationKey,
        OperatorBearerSigningKeyConfigurationKey,
        PortalOAuthJwtSigningKeyConfigurationKey
    ];

    // A secret reference must never become literal key material.
    public static async Task ResolveSecuritySecretReferencesAsync(
        ConfigurationManager configuration,
        string environmentName,
        CancellationToken cancellationToken = default)
    {
        const string awsSecretsManagerPrefix = "aws:secretsmanager:";
        var keys = SecuritySecretReferenceKeys;

        // Normalize references for direct callers as well. Program.cs finalizes source precedence
        // before its initial environment-reference pass, so security-file overrides are already visible.
        foreach (var key in keys)
        {
            ResolveEnvironmentSecretReference(configuration, key);
        }

        if (!keys.Any(key => configuration[key]?.StartsWith(
                awsSecretsManagerPrefix,
                StringComparison.OrdinalIgnoreCase) == true))
        {
            return;
        }

        using var lease = BootstrapSecretResolver.Create();
        var resolver = lease.Resolver;

        await ResolveSecuritySecretReferencesAsync(configuration, resolver, keys, environmentName, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task ResolveSecuritySecretReferencesAsync(
        ConfigurationManager configuration,
        Honua.Core.Features.Security.Abstractions.IConnectionSecretResolver resolver,
        IEnumerable<string> keys,
        string environmentName,
        CancellationToken cancellationToken = default)
    {
        const string awsSecretsManagerPrefix = "aws:secretsmanager:";
        foreach (var key in keys)
        {
            var reference = configuration[key];
            if (string.IsNullOrWhiteSpace(reference) ||
                !reference.StartsWith(awsSecretsManagerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!resolver.CanResolve(reference))
            {
                throw new InvalidOperationException(
                    $"The AWS Secrets Manager reference configured for security setting '{key}' is invalid or cannot be resolved.");
            }

            string? resolved;
            try
            {
                resolved = await resolver.ResolveSecretAsync(reference, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (IsValueFreeSecretKey(key))
                {
                    // Provider exceptions may contain the secret reference or material. The host
                    // prints startup exceptions, so keep this authentication failure value-free.
                    throw new InvalidOperationException(
                        $"Failed to resolve the security setting '{key}' from AWS Secrets Manager.");
                }

                throw new InvalidOperationException(
                    $"Failed to resolve the security setting '{key}' from AWS Secrets Manager.",
                    ex);
            }

            if (string.IsNullOrEmpty(resolved) ||
                (IsValueFreeSecretKey(key) &&
                 string.IsNullOrWhiteSpace(resolved)))
            {
                throw new InvalidOperationException(
                    $"AWS Secrets Manager returned an empty value for the security setting '{key}'.");
            }

            // Authentication handlers deliberately keep the reference and resolve it on each
            // request so a warm process observes secret rotation. Resolve once here only to fail
            // startup on an inaccessible or weak deployment credential. The audit-chain key is
            // captured at startup because a mid-process change breaks chain verification.
            // OIDC static keys are captured by bearer options at startup and require a restart to rotate.
            if (string.Equals(key, "HONUA_ADMIN_PASSWORD", StringComparison.OrdinalIgnoreCase))
            {
                AdminPasswordValidation.ValidateForEnvironment(resolved, environmentName);

                continue;
            }

            SetResolvedSecretValue(configuration, key, resolved);
        }
    }

    private static void ResolveEnvironmentSecretReference(ConfigurationManager configuration, string key)
    {
        var value = configuration[key];
        string? resolved;
        try
        {
            resolved = SecretReferenceResolver.ResolveEnvironmentReference(value, key);
        }
        catch (InvalidOperationException) when (IsValueFreeSecretKey(key))
        {
            // Startup exceptions are logged. Keep the credential or signing-key reference out of the
            // diagnostic and its inner exceptions, as with AWS resolution failures.
            throw new InvalidOperationException(
                $"Failed to resolve the security setting '{key}' from the environment.");
        }

        if (!string.Equals(value, resolved, StringComparison.Ordinal))
        {
            SetResolvedSecretValue(configuration, key, resolved);
        }
    }

    private static bool IsValueFreeSecretKey(string key)
        => string.Equals(key, OidcSigningKeyConfigurationKey, StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, ScimBearerTokenConfigurationKey, StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, OperatorBearerSigningKeyConfigurationKey, StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, PortalOAuthJwtSigningKeyConfigurationKey, StringComparison.OrdinalIgnoreCase);

    private static void SetResolvedSecretValue(ConfigurationManager configuration, string key, string? value)
    {
        // Indexer writes modify provider instances only. Reordering sources rebuilds
        // those instances and reloads the original environment/JSON references.
        // InitialData survives rebuilding and keeps this process-lifetime snapshot last.
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = value });
    }

    // Bootstrap uses the same licence resolvers as the request path, so a secret-only licence is not read as the community edition.
    internal static async Task<LicenseSnapshot> LoadBootstrapLicenseSnapshotAsync(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        using var loggerFactory = StructuredLoggingConfiguration.CreateBootstrapLoggerFactory();
        var secretResolvers = CreateBootstrapLicenseSecretResolvers(loggerFactory);
        return await FileBackedLicenseService
            .LoadBootstrapSnapshotAsync(
                configuration,
                loggerFactory,
                honorDevGrant: LicensingRegistration.IsDevGrantEnvironment(environment),
                secretResolvers: secretResolvers)
            .ConfigureAwait(false);
    }

    private static List<ILicenseContentSecretResolver> CreateBootstrapLicenseSecretResolvers(
        ILoggerFactory loggerFactory)
    {
        var resolvers = new List<ILicenseContentSecretResolver>(capacity: 2);
#if !HONUA_EXCLUDE_AWS
        resolvers.Add(new Honua.Cloud.Aws.Features.Licensing.AwsSecretsManagerLicenseContentResolver(
            loggerFactory.CreateLogger<Honua.Cloud.Aws.Features.Licensing.AwsSecretsManagerLicenseContentResolver>()));
#endif
#if !HONUA_EXCLUDE_AZURE
        resolvers.Add(new Honua.Licensing.AzureKeyVaultLicenseContentResolver(
            loggerFactory.CreateLogger<Honua.Licensing.AzureKeyVaultLicenseContentResolver>()));
#endif
#if HONUA_EXCLUDE_AWS && HONUA_EXCLUDE_AZURE
        _ = loggerFactory;
#endif
        return resolvers;
    }

    public static void AddSecurityConfiguration(ConfigurationManager configuration, IHostEnvironment environment)
    {
        const string securitySettingsFile = "appsettings.Security.json";
        configuration.AddJsonFile(securitySettingsFile, optional: true, reloadOnChange: true);

        var sources = configuration.Sources;
        var securityIndex = -1;
        for (var i = sources.Count - 1; i >= 0; i--)
        {
            if (sources[i] is JsonConfigurationSource jsonSource &&
                string.Equals(jsonSource.Path, securitySettingsFile, StringComparison.OrdinalIgnoreCase))
            {
                securityIndex = i;
                break;
            }
        }

        if (securityIndex < 0)
        {
            return;
        }

        var securitySource = sources[securityIndex];
        sources.RemoveAt(securityIndex);

        var envSettingsPath = $"appsettings.{environment.EnvironmentName}.json";
        var insertIndex = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is JsonConfigurationSource jsonSource &&
                string.Equals(jsonSource.Path, envSettingsPath, StringComparison.OrdinalIgnoreCase))
            {
                insertIndex = i;
                break;
            }
        }

        if (insertIndex < 0)
        {
            for (var i = 0; i < sources.Count; i++)
            {
                if (sources[i] is JsonConfigurationSource jsonSource &&
                    string.Equals(jsonSource.Path, "appsettings.json", StringComparison.OrdinalIgnoreCase))
                {
                    insertIndex = i + 1;
                    break;
                }
            }
        }

        if (insertIndex < 0)
        {
            insertIndex = 0;
        }

        sources.Insert(insertIndex, securitySource);
    }

    public static void RegisterConfigurationValidators(IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<LimitsOptions>>(new LimitsOptionsValidator());
        services.AddSingleton<IValidateOptions<Honua.Core.Features.Tiles.TileMatrixSetDefinitionOptions>>(
            new Honua.Core.Features.Tiles.TileMatrixSetOptionsValidator());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<CacheOptions>, Honua.Core.Features.Caching.CacheOptionsValidator>());
        services.AddSingleton<IValidateOptions<CloudStorageOptions>>(new CloudStorageOptionsValidator());
        services.AddSingleton<IValidateOptions<OidcAuthenticationOptions>, OidcAuthenticationOptionsValidator>();
        services.AddSingleton<IValidateOptions<FileUploadSecurityOptions>>(new FileUploadSecurityOptionsValidator());
    }

    // Missing content roots are created before the host builder, because the development loader throws when a declared root is absent.
    public static void EnsureStaticWebAssetContentRootsExist()
    {
        try
        {
            var manifests = Directory.EnumerateFiles(
                AppContext.BaseDirectory,
                "*.staticwebassets.runtime.json",
                SearchOption.TopDirectoryOnly);

            foreach (var stream in manifests.Select(File.OpenRead))
            {
                using (stream)
                {
                    using var document = JsonDocument.Parse(stream);

                    if (!document.RootElement.TryGetProperty("ContentRoots", out var contentRoots) ||
                        contentRoots.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var path in contentRoots.EnumerateArray()
                                 .Select(contentRoot => contentRoot.GetString())
                                 .OfType<string>()
                                 .Where(path => !string.IsNullOrWhiteSpace(path) && !Directory.Exists(path)))
                    {
                        Directory.CreateDirectory(path);
                    }
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or NotSupportedException or
                ArgumentException or JsonException)
        {
            // Best-effort hardening only. If a manifest cannot be read or a root cannot be
            // created, fall through to the loader with its normal behavior — this guard must
            // never be the reason host construction fails.
        }
    }
}
