// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Honua.TestKit.Helpers;

public static class LicenseTestSupport
{
    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly byte[] SigningSeed = RandomNumberGenerator.GetBytes(32);

    public const string KeyId = "test-key";

    public static SignedLicenseTestFile CreateSignedLicense(
        HonuaEdition edition,
        DateTimeOffset? expiresAt = null,
        string[]? entitlements = null,
        string? keyId = null,
        bool tamperSignature = false,
        object? capacity = null)
        => CreateSignedLicenseWithOptions(edition, new SignedLicenseTestOptions
        {
            ExpiresAt = expiresAt,
            Entitlements = entitlements,
            KeyId = keyId ?? KeyId,
            TamperSignature = tamperSignature,
            Capacity = capacity
        });

    public static SignedLicenseTestFile CreateSignedLicenseWithOptions(
        HonuaEdition edition,
        SignedLicenseTestOptions options)
    {
        var payload = JsonSerializer.Serialize(
            new
            {
                schema = "honua.license/v2",
                licenseId = options.LicenseId,
                licensedTo = "Honua Test Operator",
                edition = edition.ToString(),
                issuedAt = options.IssuedAt ?? DefaultIssuedAt(options.ExpiresAt),
                expiresAt = options.ExpiresAt,
                entitlements = options.Entitlements ?? ActiveEntitlementsFor(edition),
                capacity = options.Capacity
            },
            PayloadJsonOptions);
        return SignPayload(Encoding.UTF8.GetBytes(payload), options);
    }

    // A day ago, or a day before an already-past expiry, so a default license is never issued after it expires.
    private static DateTimeOffset DefaultIssuedAt(DateTimeOffset? expiresAt)
    {
        var dayAgo = DateTimeOffset.UtcNow.AddDays(-1);
        return expiresAt is { } expiry && expiry <= dayAgo ? expiry.AddDays(-1) : dayAgo;
    }

    private static SignedLicenseTestFile SignPayload(byte[] payloadBytes, SignedLicenseTestOptions options)
    {
        var privateKey = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, options.SigningSeed ?? SigningSeed);
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
        signer.Init(true, privateKey);
        signer.BlockUpdate(payloadBytes, 0, payloadBytes.Length);
        var signature = signer.GenerateSignature();
        if (options.TamperSignature)
        {
            signature[0] ^= 0xFF;
        }

        var envelope = JsonSerializer.Serialize(new
        {
            version = 2,
            signatureAlgorithm = "ML-DSA-65",
            keyId = options.KeyId,
            payload = Base64Url(payloadBytes),
            signature = Base64Url(signature)
        });

        return new SignedLicenseTestFile(
            Encoding.UTF8.GetBytes(envelope),
            "base64url:" + Base64Url(privateKey.GetPublicKeyEncoded()));
    }

    public static string[] ActiveEntitlementsFor(HonuaEdition edition)
        => FeatureCatalog.All
            .Where(feature => feature.MinimumEdition <= edition)
            .Select(feature => feature.Key)
            .ToArray();

    public static LicenseSnapshot CreateSnapshot(
        HonuaEdition edition,
        LicenseValidationState validationState = LicenseValidationState.Valid,
        string[]? entitlements = null)
    {
        var activeKeys = (entitlements ?? ActiveEntitlementsFor(edition))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var catalogEntitlements = FeatureCatalog.All
            .Select(feature => new Entitlement
            {
                Key = feature.Key,
                Name = feature.DisplayName,
                IsActive = activeKeys.Contains(feature.Key)
            })
            .ToArray();

        return new LicenseSnapshot(
            edition,
            validationState == LicenseValidationState.Valid,
            validationState,
            DateTimeOffset.UtcNow.AddDays(30),
            "Honua Test Operator",
            "lic-test-338",
            DateTimeOffset.UtcNow.AddDays(-1),
            catalogEntitlements,
            activeKeys,
            SnapshotVersion: 1,
            KeyId: KeyId);
    }

    public static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

}

public sealed record SignedLicenseTestOptions
{
    public DateTimeOffset? ExpiresAt { get; init; }
    public string[]? Entitlements { get; init; }
    public string KeyId { get; init; } = LicenseTestSupport.KeyId;
    public bool TamperSignature { get; init; }
    public object? Capacity { get; init; }
    public byte[]? SigningSeed { get; init; }
    public DateTimeOffset? IssuedAt { get; init; }
    public string LicenseId { get; init; } = "lic-test-338";
}

public sealed record SignedLicenseTestFile(byte[] LicenseData, string PublicKeySetting);

public sealed class TestLicenseEntitlementService : ILicenseEntitlementService, ILicenseStatusProvider
{
    private readonly LicenseSnapshot _snapshot;

    public TestLicenseEntitlementService(
        HonuaEdition edition,
        LicenseValidationState validationState = LicenseValidationState.Valid,
        string[]? entitlements = null)
    {
        _snapshot = LicenseTestSupport.CreateSnapshot(edition, validationState, entitlements);
    }

    public LicenseSnapshot GetSnapshot() => _snapshot;

    public LicenseStatus GetCurrentStatus()
        => new(
            _snapshot.Edition,
            _snapshot.IsValid,
            _snapshot.ExpiresAt,
            _snapshot.LicensedTo,
            _snapshot.ValidationState,
            _snapshot.LicenseId,
            _snapshot.IssuedAt,
            _snapshot.Entitlements);

    public Task<LicenseUploadResult> UploadLicenseAsync(
        Stream licenseStream,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new LicenseUploadResult(false, "Test license service does not support uploads."));

    public LicenseEntitlementDecision CheckEntitlement(string entitlementKey)
    {
        var feature = FeatureCatalog.All.FirstOrDefault(item =>
            string.Equals(item.Key, entitlementKey, StringComparison.OrdinalIgnoreCase));
        var active = _snapshot.HasEntitlement(entitlementKey);
        var upgradeMessage = active
            ? string.Empty
            : $"{feature?.DisplayName ?? entitlementKey} requires an active {feature?.MinimumEdition.ToString() ?? "paid"} entitlement. " +
                $"Current edition is {_snapshot.Edition}; install a license that includes '{entitlementKey}'.";

        return new LicenseEntitlementDecision(
            entitlementKey,
            active,
            _snapshot.Edition,
            _snapshot.ValidationState,
            feature?.MinimumEdition,
            upgradeMessage);
    }
}
