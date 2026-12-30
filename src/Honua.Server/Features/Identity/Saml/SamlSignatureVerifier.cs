// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Server.Features.Identity.Saml;

// Both the digest and the signature over SignedInfo are checked, the signed element is pinned to the assertion id, and the key must be the configured provider certificate.
internal static class SamlSignatureVerifier
{
    private const string DsigNs = "http://www.w3.org/2000/09/xmldsig#";
    private const string ExcC14nNs = "http://www.w3.org/2001/10/xml-exc-c14n#";

    private const int MaxInclusivePrefixes = 256;

    internal readonly record struct VerificationResult(bool Verified, string? Reason)
    {
        public static VerificationResult Ok() => new(true, null);

        public static VerificationResult Fail(string reason) => new(false, reason);
    }

    private readonly record struct SignedElements(XElement Signature, XElement SignedInfo, XElement Reference);

    public static VerificationResult Verify(XElement assertion, X509Certificate2 certificate)
    {
        var (elements, structureError) = ResolveSignedElements(assertion);
        if (structureError is not null || elements is null)
        {
            return VerificationResult.Fail(structureError ?? "SAML assertion is not signed.");
        }

        var signed = elements.Value;
        var referenceError = ValidateReferenceTarget(assertion, signed.Reference);
        if (referenceError is not null)
        {
            return VerificationResult.Fail(referenceError);
        }

        var prefixError = ValidateInclusivePrefixCount(signed);
        if (prefixError is not null)
        {
            return VerificationResult.Fail(prefixError);
        }

        var digestError = VerifyAssertionDigest(assertion, signed.Reference);
        if (digestError is not null)
        {
            return VerificationResult.Fail(digestError);
        }

        var signatureError = VerifySignedInfoSignature(signed, certificate);
        return signatureError is null
            ? VerificationResult.Ok()
            : VerificationResult.Fail(signatureError);
    }

    private static (SignedElements? Elements, string? Error) ResolveSignedElements(XElement assertion)
    {
        var (signature, signatureError) = FindSingleChild(assertion, XName.Get("Signature", DsigNs));
        if (signatureError is not null)
        {
            return (null, signatureError);
        }

        if (signature is null)
        {
            // No enveloped signature on the assertion => treat as unsigned and reject.
            return (null, "SAML assertion is not signed.");
        }

        var (signedInfo, signedInfoError) = FindSingleChild(signature, XName.Get("SignedInfo", DsigNs));
        if (signedInfoError is not null)
        {
            return (null, signedInfoError);
        }

        if (signedInfo is null)
        {
            return (null, "Signature is missing SignedInfo.");
        }

        var (reference, referenceError) = FindSingleChild(signedInfo, XName.Get("Reference", DsigNs));
        if (referenceError is not null)
        {
            return (null, referenceError);
        }

        if (reference is null)
        {
            return (null, "SignedInfo is missing a Reference.");
        }

        return (new SignedElements(signature, signedInfo, reference), null);
    }

    private static string? ValidateReferenceTarget(XElement assertion, XElement reference)
    {
        // Bind the reference URI to the assertion element by ID.
        var referenceUri = reference.Attribute("URI")?.Value ?? string.Empty;
        var assertionId = assertion.Attribute("ID")?.Value;
        if (string.IsNullOrEmpty(assertionId))
        {
            return "Signed assertion has no ID attribute.";
        }

        // The reference must target the assertion itself (URI="" means the enclosing document
        // root, URI="#id" targets that element). Reject signatures that point elsewhere so a
        // wrapped/foreign signed fragment cannot be substituted.
        return referenceUri.Length != 0 &&
               !string.Equals(referenceUri, "#" + assertionId, StringComparison.Ordinal)
            ? "Signature reference does not target the assertion."
            : null;
    }

    private static string? ValidateInclusivePrefixCount(SignedElements signed)
        => Math.Max(
            ReadInclusiveNamespacePrefixes(signed.Reference).Length,
            ReadCanonicalizationMethodPrefixes(signed.SignedInfo).Length) > MaxInclusivePrefixes
            ? $"A signature PrefixList may name at most {MaxInclusivePrefixes} prefixes."
            : null;

    private static string? VerifyAssertionDigest(XElement assertion, XElement reference)
    {
        // Recompute the digest of the assertion (enveloped-signature transform: the
        // Signature element is removed before canonicalization) and compare.
        var digestMethod = reference
            .Element(XName.Get("DigestMethod", DsigNs))?
            .Attribute("Algorithm")?.Value;
        var expectedDigest = reference.Element(XName.Get("DigestValue", DsigNs))?.Value?.Trim();
        if (string.IsNullOrEmpty(digestMethod) || string.IsNullOrEmpty(expectedDigest))
        {
            return "Reference is missing DigestMethod/DigestValue.";
        }

        var inclusivePrefixesForReference = ReadInclusiveNamespacePrefixes(reference);

        // Build a detached copy of the assertion with its own Signature removed (enveloped).
        // new XElement drops ancestor namespace declarations. Exclusive C14N then renders a
        // prefixed assertion (Keycloak / SimpleSAMLphp, where xmlns:saml and xmlns:xs live
        // only on the Response) as if those prefixes were undeclared, and the digest fails.
        var assertionCopy = new XElement(assertion);
        CopyInScopeNamespaceDeclarations(assertion, assertionCopy);
        assertionCopy.Element(XName.Get("Signature", DsigNs))?.Remove();

        var canonicalAssertion = ExclusiveCanonicalizer.Canonicalize(assertionCopy, inclusivePrefixesForReference);
        var actualDigest = ComputeDigest(digestMethod, canonicalAssertion);
        if (actualDigest is null)
        {
            return "Unsupported digest algorithm.";
        }

        return FixedTimeEqualsBase64(expectedDigest, actualDigest)
            ? null
            : "SAML assertion digest mismatch (tampered or wrapped).";
    }

    private static string? VerifySignedInfoSignature(SignedElements signed, X509Certificate2 certificate)
    {
        // Verify the signature over the canonicalized SignedInfo.
        var signatureMethod = signed.SignedInfo
            .Element(XName.Get("SignatureMethod", DsigNs))?
            .Attribute("Algorithm")?.Value;
        var signatureValue = signed.Signature.Element(XName.Get("SignatureValue", DsigNs))?.Value;
        if (string.IsNullOrEmpty(signatureMethod) || string.IsNullOrWhiteSpace(signatureValue))
        {
            return "Signature is missing SignatureMethod/SignatureValue.";
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signatureValue.Trim());
        }
        catch (FormatException)
        {
            return "SignatureValue is not valid base64.";
        }

        var hashAlgorithm = ResolveSignatureHash(signatureMethod);
        if (hashAlgorithm is null)
        {
            return "Unsupported signature algorithm.";
        }

        var inclusivePrefixesForSignedInfo = ReadCanonicalizationMethodPrefixes(signed.SignedInfo);
        // SignedInfo must be canonicalized in the context of its ancestors (namespaces in
        // scope), per Exclusive C14N — pass the live node so inherited namespaces resolve.
        var canonicalSignedInfo = ExclusiveCanonicalizer.Canonicalize(signed.SignedInfo, inclusivePrefixesForSignedInfo);

        return VerifySignature(certificate, signatureMethod, hashAlgorithm.Value, canonicalSignedInfo, signatureBytes)
            ? null
            : "SAML SignedInfo signature is invalid.";
    }

    // Exclusive canonicalization emits visibly utilized or explicitly inclusive prefixes, so other declarations copied here do not change the digest.
    private static void CopyInScopeNamespaceDeclarations(XElement source, XElement copy)
    {
        for (var ancestor = source.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            foreach (var attribute in ancestor.Attributes())
            {
                if (attribute.DeclaresNamespace() &&
                    !copy.Attributes().Any(existing =>
                        existing.DeclaresNamespace() && existing.DeclaredPrefix() == attribute.DeclaredPrefix()))
                {
                    copy.Add(new XAttribute(attribute));
                }
            }
        }
    }

    private static byte[]? ComputeDigest(string algorithm, byte[] data)
    {
        return algorithm switch
        {
            "http://www.w3.org/2001/04/xmlenc#sha256" => SHA256.HashData(data),
            "http://www.w3.org/2001/04/xmldsig-more#sha384" => SHA384.HashData(data),
            "http://www.w3.org/2001/04/xmlenc#sha512" => SHA512.HashData(data),
            _ => null,
        };
    }

    private static HashAlgorithmName? ResolveSignatureHash(string algorithm)
    {
        return algorithm switch
        {
            "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256" => HashAlgorithmName.SHA256,
            "http://www.w3.org/2001/04/xmldsig-more#rsa-sha384" => HashAlgorithmName.SHA384,
            "http://www.w3.org/2001/04/xmldsig-more#rsa-sha512" => HashAlgorithmName.SHA512,
            "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha256" => HashAlgorithmName.SHA256,
            "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha384" => HashAlgorithmName.SHA384,
            "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha512" => HashAlgorithmName.SHA512,
            _ => null,
        };
    }

    private static bool VerifySignature(
        X509Certificate2 certificate,
        string signatureMethod,
        HashAlgorithmName hashAlgorithm,
        byte[] canonicalSignedInfo,
        byte[] signatureBytes)
    {
        if (signatureMethod.Contains("ecdsa", StringComparison.OrdinalIgnoreCase))
        {
            using var ecdsa = certificate.GetECDsaPublicKey();
            return ecdsa is not null &&
                ecdsa.VerifyData(canonicalSignedInfo, signatureBytes, hashAlgorithm, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        using var rsa = certificate.GetRSAPublicKey();
        return rsa is not null &&
            rsa.VerifyData(canonicalSignedInfo, signatureBytes, hashAlgorithm, RSASignaturePadding.Pkcs1);
    }

    // A PrefixList on a Reference transform governs the referenced element, never SignedInfo itself.
    private static string[] ReadCanonicalizationMethodPrefixes(XElement signedInfo)
    {
        var canonicalizationMethod = signedInfo.Element(XName.Get("CanonicalizationMethod", DsigNs));
        return canonicalizationMethod is null ? [] : ReadInclusiveNamespacePrefixes(canonicalizationMethod);
    }

    // The CanonicalizationMethod/Transform may carry an <ec:InclusiveNamespaces PrefixList="..."/> child.
    private static string[] ReadInclusiveNamespacePrefixes(XElement signedElementParent)
        => signedElementParent.Descendants()
            .Where(e => e.Name.LocalName == "InclusiveNamespaces" &&
                        string.Equals(e.Name.NamespaceUri(), ExcC14nNs, StringComparison.Ordinal))
            .Select(e => e.Attribute("PrefixList")?.Value ?? string.Empty)
            .SelectMany(static list => list.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static (XElement? Element, string? Error) FindSingleChild(XElement parent, XName name)
    {
        var matches = parent.Elements(name).Take(2).ToArray();
        return matches.Length switch
        {
            0 => (null, null),
            1 => (matches[0], null),
            _ => (null, $"Signature contains multiple {name.LocalName} elements."),
        };
    }

    private static bool FixedTimeEqualsBase64(string expectedBase64, byte[] actual)
    {
        byte[] expected;
        try
        {
            expected = Convert.FromBase64String(expectedBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
