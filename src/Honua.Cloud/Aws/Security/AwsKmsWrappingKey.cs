// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Security.Cryptography;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Amazon.Runtime.SharedInterfaces;
using Amazon.SecurityToken;
using Honua.ControlPlane.Security;

namespace Honua.Aws.Security;

internal sealed class AwsKmsWrappingKey : IManagedWrappingKey, IDisposable
{
    private readonly string _keyArn;
    private readonly FrozenSet<string> _allowedDecryptKeyArns;
    private readonly AmazonKeyManagementServiceClient _client;
    private readonly RegionalWebIdentityCredentials? _webIdentity;

    private AwsKmsWrappingKey(string keyArn, IEnumerable<string>? allowedDecryptKeyArns = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyArn);
        _keyArn = keyArn.Trim();
        _allowedDecryptKeyArns = BuildAllowedDecryptKeyArns(_keyArn, allowedDecryptKeyArns);
        var region = RegionEndpoint.GetBySystemName(_keyArn.Split(':')[3]);
        var config = new AmazonKeyManagementServiceConfig
        {
            RegionEndpoint = region,
            AuthenticationRegion = region.SystemName,
            MaxErrorRetry = 2,
            Timeout = TimeSpan.FromSeconds(10)
        };
        _webIdentity = RegionalWebIdentityCredentials.CreateIfConfigured(region, new ProjectedRole(
            Environment.GetEnvironmentVariable(AssumeRoleWithWebIdentityCredentials.WebIdentityTokenFileEnvVariable),
            Environment.GetEnvironmentVariable(AssumeRoleWithWebIdentityCredentials.RoleArnEnvVariable),
            Environment.GetEnvironmentVariable(AssumeRoleWithWebIdentityCredentials.RoleSessionNameEnvVariable)));
        _client = _webIdentity is null
            ? new AmazonKeyManagementServiceClient(config)
            : new AmazonKeyManagementServiceClient(_webIdentity.Credentials, config);
    }

    public static IManagedWrappingKey Create(string keyArn) => new AwsKmsWrappingKey(keyArn);

    public static IManagedWrappingKey Create(string keyArn, IEnumerable<string>? allowedDecryptKeyArns)
        => new AwsKmsWrappingKey(keyArn, allowedDecryptKeyArns);

    internal static FrozenSet<string> BuildAllowedDecryptKeyArns(
        string activeKeyArn, IEnumerable<string>? previousKeyArns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activeKeyArn);
        var activeKey = activeKeyArn.Trim();
        var allowed = new HashSet<string>(StringComparer.Ordinal) { activeKey };
        if (previousKeyArns is not null)
        {
            foreach (var candidate in previousKeyArns.Where(static candidate => !string.IsNullOrWhiteSpace(candidate)))
            {
                allowed.Add(candidate.Trim());
            }
        }

        if (allowed.Count > 1)
        {
            ValidateMultiKeyRotationArns(activeKey, allowed);
        }

        return allowed.ToFrozenSet(StringComparer.Ordinal);
    }

    private static void ValidateMultiKeyRotationArns(string activeKey, HashSet<string> previousKeyArns)
    {
        const string canonicalMessage =
            "Multi-key KMS rotation requires canonical key ARNs (arn:<partition>:kms:<region>:<account>:key/<id>), not alias ARNs or bare key IDs.";
        if (!IsCanonicalKmsKeyArn(activeKey))
        {
            throw new ArgumentException(canonicalMessage, nameof(previousKeyArns));
        }

        var activeRegion = activeKey.Split(':')[3];
        foreach (var arn in previousKeyArns)
        {
            if (!IsCanonicalKmsKeyArn(arn))
            {
                throw new ArgumentException(canonicalMessage, nameof(previousKeyArns));
            }

            if (!string.Equals(arn.Split(':')[3], activeRegion, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Multi-key KMS rotation requires all key ARNs to be in the same AWS region.",
                    nameof(previousKeyArns));
            }
        }
    }

    private static bool IsCanonicalKmsKeyArn(string arn)
    {
        var parts = arn.Split(':');
        return parts.Length == 6
            && parts[0].Equals("arn", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(parts[1])
            && parts[2].Equals("kms", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(parts[3])
            && !string.IsNullOrEmpty(parts[4])
            && parts[5].StartsWith("key/", StringComparison.Ordinal)
            && parts[5].Length > 4;
    }

    internal static string? ResolveDecryptKeyId(string activeKeyArn, IReadOnlySet<string> allowedDecryptKeyArns)
        => allowedDecryptKeyArns.Count == 1 ? activeKeyArn : null;

    internal static void EnsureAllowedDecryptKey(
        string? requestKeyId, string? responseKeyId, IReadOnlySet<string> allowedDecryptKeyArns)
    {
        // Single-key mode pins DecryptRequest.KeyId so AWS KMS enforces the key (including alias ARNs).
        // Multi-key rotation omits DecryptRequest.KeyId and verifies the canonical response KeyId here.
        if (requestKeyId is not null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(responseKeyId) || !allowedDecryptKeyArns.Contains(responseKeyId))
        {
            throw new CryptographicException("AWS KMS unwrapped a data key using an unexpected key.");
        }
    }

    public async Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(plaintext, writable: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var response = await _client.EncryptAsync(new EncryptRequest
            {
                KeyId = _keyArn,
                Plaintext = input,
                EncryptionContext = GetEncryptionContext(context)
            }, timeout.Token).ConfigureAwait(false);
            using var ciphertext = response.CiphertextBlob;
            return ciphertext.ToArray();
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new CryptographicException("AWS KMS could not wrap a data key.");
        }
    }

    public async Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(ciphertext, writable: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var requestKeyId = ResolveDecryptKeyId(_keyArn, _allowedDecryptKeyArns);
            var response = await _client.DecryptAsync(new DecryptRequest
            {
                KeyId = requestKeyId,
                CiphertextBlob = input,
                EncryptionContext = GetEncryptionContext(context)
            }, timeout.Token).ConfigureAwait(false);
            return ExtractVerifiedPlaintext(requestKeyId, response, _allowedDecryptKeyArns);
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new CryptographicException("AWS KMS could not unwrap a data key.");
        }
    }

    internal static byte[] ExtractVerifiedPlaintext(
        string? requestKeyId, DecryptResponse response, IReadOnlySet<string> allowedDecryptKeyArns)
    {
        using var plaintext = response.Plaintext;
        try
        {
            EnsureAllowedDecryptKey(requestKeyId, response.KeyId, allowedDecryptKeyArns);
            return plaintext.ToArray();
        }
        finally
        {
            if (plaintext is not null && plaintext.TryGetBuffer(out var buffer))
            {
                CryptographicOperations.ZeroMemory(buffer.AsSpan());
            }
        }
    }

    private static Dictionary<string, string> GetEncryptionContext(ManagedKeyContext binding)
    {
        var context = new Dictionary<string, string>(StringComparer.Ordinal) { ["HonuaPurpose"] = binding.Purpose };
        if (binding.ConnectionId is { } connectionId)
        {
            context.Add("ConnectionId", connectionId);
        }

        if (binding.TenantId is { } tenantId)
        {
            context.Add("TenantId", tenantId);
        }

        return context;
    }

    public void Dispose()
    {
        _client.Dispose();
        _webIdentity?.Dispose();
    }

    internal readonly record struct ProjectedRole(string? TokenFile, string? RoleArn, string? SessionName);

    // The SDK handles token rotation and credential refresh. Construct the regional STS client
    // explicitly because its default factory discovers STS through reflection in untrimmed builds.
    internal sealed class RegionalWebIdentityCredentials : IDisposable
    {
        private RegionalWebIdentityCredentials(RegionEndpoint region, ProjectedRole role)
        {
            Sts = new AmazonSecurityTokenServiceClient(new AnonymousAWSCredentials(), new AmazonSecurityTokenServiceConfig
            {
                RegionEndpoint = region,
                AuthenticationRegion = region.SystemName,
                MaxErrorRetry = 2,
                Timeout = TimeSpan.FromSeconds(10)
            });
            Credentials = new RefreshingCredentials(Sts, role);
        }

        internal AmazonSecurityTokenServiceClient Sts { get; }
        internal AssumeRoleWithWebIdentityCredentials Credentials { get; }

        internal static RegionalWebIdentityCredentials? CreateIfConfigured(RegionEndpoint region, ProjectedRole role)
        {
            if (string.IsNullOrWhiteSpace(role.TokenFile) && string.IsNullOrWhiteSpace(role.RoleArn))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(role.TokenFile) || string.IsNullOrWhiteSpace(role.RoleArn))
            {
                throw new InvalidOperationException("Projected AWS identity requires both a token file and a role ARN.");
            }

            return new RegionalWebIdentityCredentials(region, role);
        }

        public void Dispose()
        {
            Credentials.Dispose();
            Sts.Dispose();
        }

        private sealed class RefreshingCredentials(ICoreAmazonSTS sts, ProjectedRole role)
            : AssumeRoleWithWebIdentityCredentials(role.TokenFile, role.RoleArn, role.SessionName)
        {
            protected override ICoreAmazonSTS CreateClient() => sts;
        }
    }
}
