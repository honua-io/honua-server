// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.ControlPlane;

internal sealed class DataProtectionExecutionJobSecrets : IExecutionJobSecretProtector
{
    internal const string Marker = "dp1:";

    private readonly Lazy<IDataProtector> _protector;
    private readonly Lazy<IDataProtector> _sealer;

    public DataProtectionExecutionJobSecrets(IDataProtectionProvider dataProtection)
    {
        _protector = new(() => dataProtection.CreateProtector(Purpose));
        _sealer = new(() => dataProtection.CreateProtector(SealPurpose));
    }

    // The shared key ring is stored through JobStoreDatabase, which holds this protector, so the
    // provider is resolved on first use rather than while JobStoreDatabase is being built.
    public DataProtectionExecutionJobSecrets(IServiceProvider services)
    {
        _protector = new(() => services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose));
        _sealer = new(() => services.GetRequiredService<IDataProtectionProvider>().CreateProtector(SealPurpose));
    }

    private const string Purpose = "Honua.ExecutionJobs.Secrets";
    private const string ScopedPurpose = "Honua.ExecutionJobs.Secrets.v2";
    private const string SealPurpose = "Honua.ExecutionJobs.SubmitterSeal.v1";

    public string Protect(string value)
        => Marker + _protector.Value.Protect(value);

    public string Unprotect(string stored)
    {
        if (!stored.StartsWith(Marker, StringComparison.Ordinal))
        {
            throw new CryptographicException("The job credential envelope is invalid.");
        }

        return _protector.Value.Unprotect(stored[Marker.Length..]);
    }

    public string Protect(string operationId, string parameterName, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        return Marker + CreateScopedProtector(operationId, parameterName).Protect(value);
    }

    public string Unprotect(string operationId, string parameterName, string stored)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        if (!stored.StartsWith(Marker, StringComparison.Ordinal))
        {
            throw new CryptographicException("The job credential envelope is invalid.");
        }

        var payload = stored[Marker.Length..];
        try
        {
            return CreateScopedProtector(operationId, parameterName).Unprotect(payload);
        }
        catch (CryptographicException)
        {
            // Safe backward-compat read fallback for pre-upgrade rows protected under the static v1 purpose.
            // Scoped v2 ciphertexts use a distinct derived purpose chain and cannot be unwrapped by the v1
            // protector or by any mismatched (operationId, parameterName) pair.
            return _protector.Value.Unprotect(payload);
        }
    }

    private IDataProtector CreateScopedProtector(string operationId, string parameterName)
        => _protector.Value.CreateProtector(ScopedPurpose, operationId, parameterName);

    public string Seal(string digest) => Marker + _sealer.Value.Protect(digest);

    public bool VerifySeal(string digest, string seal)
    {
        if (!seal.StartsWith(Marker, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var sealedDigest = _sealer.Value.Unprotect(seal[Marker.Length..]);
            return CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(sealedDigest),
                System.Text.Encoding.UTF8.GetBytes(digest));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
