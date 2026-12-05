// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Honua.Server.Features.Operations;

internal enum KeyRingEnvironment
{
    Production,
    Development,
    Test,
}

// A certificate or a secret is mandatory whenever the durable channel is composed, because ciphertext in the same store as the keys is not a boundary.
internal static class OperationSecretKeyRingProtection
{
    internal const string CertificatePathKey = "Operations:SecretChannel:KeyRingCertificatePath";
    internal const string CertificatePasswordKey = "Operations:SecretChannel:KeyRingCertificatePassword";

    internal const uint PublishedContainerUserId = 1001;

    internal const uint PublishedContainerGroupId = 1001;

    internal const UnixFileMode RootOwnedGroupReadMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;

    internal const string CertificateMaterialKey = "Operations:SecretChannel:KeyRingCertificatePkcs12";

    internal const string SecretKey = "Operations:SecretChannel:KeyRingSecret";

    internal readonly record struct MaterializedKeyRing(string Path, string? Password);

    internal readonly record struct DecodedPkcs12Material(byte[] Bytes, string? Password);

    internal static DecodedPkcs12Material DecodePkcs12Material(string material)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(material);
        string? password = null;
        byte[] bytes;
        var trimmed = material.Trim();
        try
        {
            if (trimmed.StartsWith('{'))
            {
                using var document = JsonDocument.Parse(trimmed);
                if (!document.RootElement.TryGetProperty("pkcs12", out var pkcs12) ||
                    pkcs12.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(pkcs12.GetString()))
                {
                    throw new InvalidOperationException(
                        $"'{CertificateMaterialKey}' JSON must contain a pkcs12 string.");
                }

                bytes = Convert.FromBase64String(pkcs12.GetString()!);
                if (document.RootElement.TryGetProperty("password", out var passwordElement) &&
                    passwordElement.ValueKind == JsonValueKind.String)
                {
                    password = passwordElement.GetString();
                }
            }
            else
            {
                bytes = Convert.FromBase64String(trimmed);
            }
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new InvalidOperationException(
                $"'{CertificateMaterialKey}' is not a PKCS#12 bundle.",
                exception);
        }

        if (bytes.Length == 0)
        {
            throw new InvalidOperationException($"'{CertificateMaterialKey}' did not contain a certificate.");
        }

        return new DecodedPkcs12Material(bytes, password);
    }

    public static MaterializedKeyRing WritePkcs12Material(string material)
    {
        var decoded = DecodePkcs12Material(material);
        try
        {
            // A private key lands on disk here, so the file is created privately and
            // uniquely rather than written and then tightened. UnixCreateMode applies
            // 0600 at open(2) time and CreateNew (O_EXCL) refuses an existing path.
            var temporaryRoot = Path.GetTempPath();
            Directory.CreateDirectory(temporaryRoot);
            var path = Path.Join(
                temporaryRoot,
                $"honua-operation-keyring-{Guid.NewGuid():N}.pfx");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(path, options))
            {
                stream.Write(decoded.Bytes);
            }

            return new MaterializedKeyRing(path, decoded.Password);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded.Bytes);
        }
    }

    internal static X509Certificate2 LoadPkcs12FromMemory(string material, string? fallbackPassword = null)
    {
        var decoded = DecodePkcs12Material(material);
        var effectivePassword = !string.IsNullOrEmpty(decoded.Password) ? decoded.Password : fallbackPassword;
        X509Certificate2 certificate;
        try
        {
            certificate = string.IsNullOrEmpty(effectivePassword)
                ? X509CertificateLoader.LoadPkcs12(decoded.Bytes, password: null)
                : X509CertificateLoader.LoadPkcs12(decoded.Bytes, effectivePassword);
        }
        catch (CryptographicException exception)
        {
            throw new InvalidOperationException(
                $"'{CertificateMaterialKey}' could not be loaded as a PKCS#12 certificate ({exception.GetType().Name}). Check the bundle and its export password.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded.Bytes);
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                $"'{CertificateMaterialKey}' must reference a certificate with a private key.");
        }

        return certificate;
    }

    // With a system database, every environment except Test keeps the key ring there. Development does so once
    // a certificate or secret protects it; elsewhere one is mandatory.
    public static bool UsesDurableKeyRing(KeyRingEnvironment environment, IConfiguration configuration)
        => environment switch
        {
            KeyRingEnvironment.Test => false,
            KeyRingEnvironment.Development => HasConfiguredProtector(configuration),
            _ => true,
        };

    public static bool HasConfiguredProtector(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return !string.IsNullOrWhiteSpace(configuration[SecretKey])
            || !string.IsNullOrWhiteSpace(configuration[CertificatePathKey])
            || !string.IsNullOrWhiteSpace(configuration[CertificateMaterialKey]);
    }

    internal static bool IsReadable(uint owner, uint group, UnixFileMode mode, uint userId, uint groupId)
    {
        if (owner == userId && (mode & UnixFileMode.UserRead) != 0)
        {
            return true;
        }

        if (group == groupId && (mode & UnixFileMode.GroupRead) != 0)
        {
            return true;
        }

        return (mode & UnixFileMode.OtherRead) != 0;
    }

    internal static bool IsRootOwnedMode0640(uint owner, uint group, UnixFileMode mode, uint processGroup)
        => owner == 0 && group == processGroup && mode == RootOwnedGroupReadMode;

    // A configured certificate is always loaded, so a broken mount is refused instead of masked by the secret.
    public static OperationKeyRingProtector ResolveProtector(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var secret = configuration[SecretKey];
        var material = string.IsNullOrWhiteSpace(secret) ? null : SecretKeyRingMaterial.Parse(secret);
        var hasCertificate = !string.IsNullOrWhiteSpace(configuration[CertificatePathKey])
            || !string.IsNullOrWhiteSpace(configuration[CertificateMaterialKey]);
        var certificate = material is null || hasCertificate
            ? Resolve(configuration)
            : null;
        return new OperationKeyRingProtector(certificate, material);
    }

    public static X509Certificate2 Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var path = configuration[CertificatePathKey];
        if (string.IsNullOrWhiteSpace(path))
        {
            var inlineMaterial = configuration[CertificateMaterialKey];
            if (!string.IsNullOrWhiteSpace(inlineMaterial))
            {
                return LoadPkcs12FromMemory(inlineMaterial, configuration[CertificatePasswordKey]);
            }

            throw new InvalidOperationException(
                $"'{CertificatePathKey}' is required outside Development and Test whenever a database is configured "
                + "('ConnectionStrings:DefaultConnection'): the operation key ring is stored in that database and this "
                + $"certificate protects it. Mount a PKCS#12 certificate and set '{CertificatePathKey}', or on a "
                + $"host that cannot mount files set '{CertificateMaterialKey}' to a Secrets Manager reference "
                + $"for the bundle. Without a certificate, set '{SecretKey}' to a random secret of at least "
                + $"{SecretKeyRingMaterial.MinimumSecretLength} characters kept outside the database.");
        }

        if (!File.Exists(path))
        {
            // Configured-but-missing is an operator error, not a reason to silently downgrade
            // to an unencrypted key ring.
            throw new InvalidOperationException(
                $"'{CertificatePathKey}' is set to '{path}', but no certificate exists at that path.");
        }

        var password = configuration[CertificatePasswordKey];
        try
        {
            // A mode 000 mount makes the PKCS#12 loader throw CryptographicException.
            // Probe the file first so that case stays the ownership refusal.
            using var probe = File.OpenRead(path);
        }
        catch (Exception exception) when (IsCertificateUnreadable(exception))
        {
            throw UnreadableMount(path, exception);
        }

        X509Certificate2 certificate;
        try
        {
            certificate = string.IsNullOrEmpty(password)
                ? X509CertificateLoader.LoadPkcs12FromFile(path, password: null)
                : X509CertificateLoader.LoadPkcs12FromFile(path, password);
        }
        catch (CryptographicException exception) when (IsCertificateUnreadable(exception))
        {
            throw UnreadableMount(path, exception);
        }
        catch (CryptographicException exception)
        {
            // A bad file or export password throws CryptographicException, not
            // InvalidOperationException. The exception text can describe the certificate,
            // so the refusal names only the exception type.
            throw new InvalidOperationException(
                $"'{CertificatePathKey}' could not be loaded as a PKCS#12 certificate ({exception.GetType().Name}). Check the file and its export password.");
        }
        catch (Exception exception) when (IsCertificateUnreadable(exception))
        {
            // A bind mount keeps the host mode. uid 1001 cannot read a root-owned 0640
            // file unless the file's group is the process group. Do not ask the operator
            // to grant other-read; the export password still encrypts the PKCS#12.
            throw UnreadableMount(path, exception);
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                $"'{CertificatePathKey}' must reference a certificate with a private key.");
        }

        return certificate;
    }

    private static bool IsCertificateUnreadable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is UnauthorizedAccessException or IOException)
            {
                return true;
            }
        }

        return false;
    }

    private static InvalidOperationException UnreadableMount(string path, Exception exception)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return new InvalidOperationException(
                $"'{CertificatePathKey}' is set to '{path}', but this process cannot read it.",
                exception);
        }

        var supported = IsRootOwnedMode0640(
                owner: 0,
                group: PublishedContainerGroupId,
                RootOwnedGroupReadMode,
                PublishedContainerGroupId)
            && IsReadable(
                owner: 0,
                group: PublishedContainerGroupId,
                RootOwnedGroupReadMode,
                PublishedContainerUserId,
                PublishedContainerGroupId);
        var message = supported
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"'{CertificatePathKey}' is set to '{path}', but this process cannot read it. A root-owned mode 0640 PKCS#12 is accepted when its group is the server group. The published image is uid {PublishedContainerUserId}, gid {PublishedContainerGroupId}. Other-read is not required. The export password still encrypts the PKCS#12. '{CertificateMaterialKey}' is available when a mount is not possible.")
            : $"'{CertificatePathKey}' is set to '{path}', but this process cannot read it.";
        return new InvalidOperationException(message, exception);
    }
}
