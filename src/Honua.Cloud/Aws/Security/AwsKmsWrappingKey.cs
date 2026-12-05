// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
    private readonly AmazonKeyManagementServiceClient _client;
    private readonly RegionalWebIdentityCredentials? _webIdentity;

    private AwsKmsWrappingKey(string keyArn)
    {
        _keyArn = keyArn;
        var region = RegionEndpoint.GetBySystemName(keyArn.Split(':')[3]);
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
            var response = await _client.DecryptAsync(new DecryptRequest
            {
                KeyId = _keyArn,
                CiphertextBlob = input,
                EncryptionContext = GetEncryptionContext(context)
            }, timeout.Token).ConfigureAwait(false);
            using var plaintext = response.Plaintext;
            var result = plaintext.ToArray();
            if (plaintext.TryGetBuffer(out var buffer))
            {
                CryptographicOperations.ZeroMemory(buffer.AsSpan());
            }

            return result;
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new CryptographicException("AWS KMS could not unwrap a data key.");
        }
    }

    private static Dictionary<string, string> GetEncryptionContext(ManagedKeyContext binding)
    {
        var context = new Dictionary<string, string>(StringComparer.Ordinal) { ["HonuaPurpose"] = binding.Purpose };
        if (binding.ConnectionId is { } connectionId)
        {
            context.Add("ConnectionId", connectionId);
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
