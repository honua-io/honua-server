// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Honua.Core.Features.Infrastructure.Internal;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication.ClientCertificates;

internal static partial class ClientCertificateTlsObservation
{
    // Kestrel handles absent/unconvertible certificates before invoking this delegate.
    // Its default decision for a present certificate is policyErrors == None, extended here
    // to accept chain-only errors when the leaf validates against configured custom trust anchors.
    internal static void Configure(
        HttpsConnectionAdapterOptions options,
        ILogger logger,
        IOptionsMonitor<ClientCertificateAuthenticationOptions>? certificateOptions = null)
    {
        var validator = options.ClientCertificateValidation;
        options.ClientCertificateValidation = (certificate, chain, policyErrors) =>
        {
            // Preserve custom decisions and exceptions; observation is never validation.
            var accepted = validator is not null
                ? validator.Invoke(certificate, chain, policyErrors)
                : policyErrors == SslPolicyErrors.None
                  || (policyErrors == SslPolicyErrors.RemoteCertificateChainErrors
                      && IsAcceptedByCustomAnchors(certificate, chain, certificateOptions?.CurrentValue));
            try
            {
                if (!accepted)
                {
                    var statuses = chain == null
                        ? X509ChainStatusFlags.NoError
                        : chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError,
                            static (flags, status) => flags | status.Status);
                    Rejected(logger, certificate.GetCertHashString(HashAlgorithmName.SHA256),
                        certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime(),
                        policyErrors, statuses, accepted);
                }
            }
            catch (Exception)
            {
                // A broken diagnostic sink must not change the TLS validation decision.
            }

            return accepted;
        };
    }

    private static bool IsAcceptedByCustomAnchors(
        X509Certificate2 certificate,
        X509Chain? chain,
        ClientCertificateAuthenticationOptions? options)
    {
        if (options is null ||
            options.Mode == ClientCertificateAuthenticationMode.Disabled ||
            options.TrustProfiles.Length == 0)
        {
            return false;
        }

        var anchors = new List<X509Certificate2>();
        using var customChain = new X509Chain();
        try
        {
            if (!TryLoadConfiguredAnchors(options, customChain, anchors))
            {
                return false;
            }

            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            CopyIntermediateCertificates(chain, customChain);
            return customChain.Build(certificate);
        }
        finally
        {
            DeferredDisposal.DisposeAll(anchors);
        }
    }

    private static bool TryLoadConfiguredAnchors(
        ClientCertificateAuthenticationOptions options,
        X509Chain customChain,
        List<X509Certificate2> anchors)
    {
        var environmentId = options.EnvironmentId?.Trim();
        foreach (var profile in options.TrustProfiles)
        {
            if (!IsEligibleProfile(profile, environmentId))
            {
                continue;
            }

            AddProfileAnchors(profile.CustomTrustAnchorCertificates, customChain, anchors);
        }

        return anchors.Count > 0;
    }

    private static bool IsEligibleProfile(ClientCertificateTrustProfileOptions profile, string? environmentId)
        => profile.Enabled
           && profile.CustomTrustAnchorCertificates.Length > 0
           && (string.IsNullOrWhiteSpace(environmentId)
               || string.Equals(profile.EnvironmentId.Trim(), environmentId, StringComparison.OrdinalIgnoreCase));

    private static void AddProfileAnchors(
        IReadOnlyList<string> configuredAnchors,
        X509Chain customChain,
        List<X509Certificate2> anchors)
    {
        foreach (var configured in configuredAnchors)
        {
            if (!ClientCertificateValidator.TryParseTrustAnchor(configured, out var parsed))
            {
                continue;
            }

            anchors.Add(parsed);
            customChain.ChainPolicy.CustomTrustStore.Add(parsed);
        }
    }

    private static void CopyIntermediateCertificates(X509Chain? sourceChain, X509Chain targetChain)
    {
        if (sourceChain is null)
        {
            return;
        }

        for (var i = 1; i < sourceChain.ChainElements.Count; i++)
        {
            targetChain.ChainPolicy.ExtraStore.Add(sourceChain.ChainElements[i].Certificate);
        }

        foreach (var extra in sourceChain.ChainPolicy.ExtraStore)
        {
            targetChain.ChainPolicy.ExtraStore.Add(extra);
        }
    }

    [LoggerMessage(EventId = 4147, Level = LogLevel.Warning,
        Message = "TLS client certificate leaf {LeafSha256}, valid {NotBeforeUtc:o} through {NotAfterUtc:o}, policy {PolicyErrors}, chain {ChainStatus}, accepted {Accepted}.")]
    private static partial void Rejected(ILogger logger, string leafSha256,
        DateTime notBeforeUtc, DateTime notAfterUtc, SslPolicyErrors policyErrors,
        X509ChainStatusFlags chainStatus, bool accepted);
}
