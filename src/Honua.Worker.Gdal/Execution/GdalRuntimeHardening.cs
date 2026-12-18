// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalRuntimeHardening
{
    private const string BlockedCurlExtension = ".honua-vsi-blocked";

    // Only an invocation whose arguments include an object-store path declared through
    // GdalRemoteInputScope keeps remote VSI; every other one, including every
    // untrusted-blob executor, gets the remote handlers neutralized. The S3 and Azure
    // settings are execution-owned and projected only for those trusted invocations;
    // the durable job descriptor stays limited to bucket and key.
    public static IReadOnlyDictionary<string, string> BuildEnvironment(
        GdalHardeningOptions options,
        bool inputReferencesRemoteVsi,
        AwsS3Options? s3Options = null,
        AzureBlobOptions? azureOptions = null,
        bool inputReferencesS3Vsi = false,
        bool inputReferencesAzureVsi = false,
        Func<string, string?>? environmentVariableReader = null,
        bool allowVrtOutputProbe = false)
    {
        ArgumentNullException.ThrowIfNull(options);

        var skipValue = GdalRegisteredDriverCatalog.FormatSkipEnvironmentValue(
            allowVrtOutputProbe
                ? EffectiveSkipDriversForVrtOutputProbe(options)
                : EffectiveSkipDrivers(options));

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Positive driver allowlist enforced through GDAL_SKIP: in GDAL 3.x,
            // GDALDriverManager::AutoSkipDrivers() unloads both raster and vector
            // drivers from GDAL_SKIP (every registered driver outside the active
            // allowlist plus explicit SkipDrivers denials). Only an explicit
            // GdalVrtProbeScope-authorized gdalwarp -of VRT probe omits "VRT".
            ["GDAL_SKIP"] = skipValue,

            // Never negotiate around an invalid TLS certificate.
            ["GDAL_HTTP_UNSAFESSL"] = "NO",

            // The GML driver otherwise fetches the xsi:schemaLocation an input
            // names, which turns an uploaded file into an outbound request.
            ["GML_DOWNLOAD_SCHEMA"] = "NO",

            // Prevent GDAL from loading or writing Persistent Auxiliary Metadata
            // (.aux.xml) sidecars for untrusted inputs.
            ["GDAL_PAM_ENABLED"] = "NO",

            // Cap GDAL's raster block cache in MiB so subprocesses respect container
            // memory bounds rather than defaulting to 5% of host physical RAM.
            ["GDAL_CACHEMAX"] = FormatCacheMaxMegabytes(options.CacheMaxMegabytes),
        };

        if (options.DisableRemoteVsiForLocalInputs && !inputReferencesRemoteVsi)
        {
            // Local-scratch-only invocation (every untrusted-blob path): neutralize the
            // remote virtual-filesystem handlers. Gating the /vsicurl-family allow-list
            // to an extension no real input carries blocks arbitrary-URL range reads;
            // suppressing directory pre-scan and HTTP retries closes the residual reach.
            env["CPL_VSIL_CURL_ALLOWED_EXTENSIONS"] = BlockedCurlExtension;
            env["GDAL_HTTP_MAX_RETRY"] = "0";
            env["GDAL_HTTP_CONNECTTIMEOUT"] = "2";
            env["GDAL_DISABLE_READDIR_ON_OPEN"] = "EMPTY_DIR";
        }

        if (inputReferencesS3Vsi && s3Options is not null)
        {
            AddS3Environment(env, s3Options);
            if (string.IsNullOrWhiteSpace(s3Options.AccessKeyId)
                && string.IsNullOrWhiteSpace(s3Options.SecretAccessKey))
            {
                AddAmbientS3Credentials(env, environmentVariableReader ?? Environment.GetEnvironmentVariable);
            }
        }

        if (inputReferencesAzureVsi && azureOptions is not null)
        {
            AddAzureEnvironment(env, azureOptions);
        }

        return env;
    }

    public static IReadOnlyList<string> EffectiveSkipDrivers(GdalHardeningOptions options)
        => ComputeEffectiveSkipDrivers(options, GdalVrtProbeMode.DisallowVrt);

    public static IReadOnlyList<string> EffectiveSkipDriversForVrtOutputProbe(GdalHardeningOptions options)
        => ComputeEffectiveSkipDrivers(options, GdalVrtProbeMode.AllowVrtOutputProbe);

    private static IReadOnlyList<string> ComputeEffectiveSkipDrivers(
        GdalHardeningOptions options,
        GdalVrtProbeMode vrtProbeMode)
    {
        ArgumentNullException.ThrowIfNull(options);

        var configuredAllowed = (IReadOnlyCollection<string>)(options.AllowedDrivers ?? []);
        var scopedAllowed = GdalDriverAllowlistScope.CurrentAllowedDrivers;
        var allowed = scopedAllowed is { Count: > 0 }
            ? IntersectAllowedDrivers(scopedAllowed, configuredAllowed)
            : configuredAllowed;

        return GdalRegisteredDriverCatalog.ComputeSkipList(new GdalDriverSkipRequest
        {
            AllowedDrivers = allowed,
            ExplicitSkipDrivers = (IReadOnlyCollection<string>)(options.SkipDrivers ?? []),
            VrtProbeMode = vrtProbeMode,
        });
    }

    private static List<string> IntersectAllowedDrivers(
        IReadOnlyCollection<string> scopedAllowed,
        IReadOnlyCollection<string> configuredAllowed)
    {
        if (configuredAllowed.Count == 0)
        {
            return [];
        }

        var configuredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var driver in configuredAllowed)
        {
            var trimmed = driver?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                configuredSet.Add(trimmed);
            }
        }

        var intersection = new List<string>(scopedAllowed.Count);
        foreach (var driver in scopedAllowed)
        {
            var trimmed = driver?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && configuredSet.Contains(trimmed))
            {
                intersection.Add(trimmed);
            }
        }

        return intersection;
    }

    private static void AddAmbientS3Credentials(
        Dictionary<string, string> env,
        Func<string, string?> environmentVariableReader)
    {
        foreach (var name in new[] { "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN" })
        {
            var value = environmentVariableReader(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                env[name] = value;
            }
        }
    }

    private static void AddS3Environment(Dictionary<string, string> env, AwsS3Options options)
    {
        if (!string.IsNullOrWhiteSpace(options.AccessKeyId))
        {
            env["AWS_ACCESS_KEY_ID"] = options.AccessKeyId;
        }

        if (!string.IsNullOrWhiteSpace(options.SecretAccessKey))
        {
            env["AWS_SECRET_ACCESS_KEY"] = options.SecretAccessKey;
        }

        if (!string.IsNullOrWhiteSpace(options.Region))
        {
            env["AWS_REGION"] = options.Region.Trim();
        }

        if (options.ForcePathStyle)
        {
            env["AWS_VIRTUAL_HOSTING"] = "FALSE";
        }

        if (string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            return;
        }

        var serviceUrl = options.ServiceUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "FileStorage:AwsS3:ServiceUrl must be an absolute HTTP or HTTPS URL for GDAL /vsis3 access.");
        }

        // The worker image pins GDAL >= 3.11, where AWS_S3_ENDPOINT accepts a full
        // URL. Keeping the scheme preserves the registered endpoint's transport;
        // AWS_HTTPS is also set for clarity and compatibility with older dev CLIs.
        env["AWS_S3_ENDPOINT"] = serviceUrl;
        env["AWS_HTTPS"] = endpoint.Scheme == Uri.UriSchemeHttps ? "YES" : "NO";
    }

    private static void AddAzureEnvironment(
        Dictionary<string, string> env,
        AzureBlobOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            env["AZURE_STORAGE_CONNECTION_STRING"] = options.ConnectionString.Trim();
        }
    }

    public static IReadOnlyList<string> ToDockerEnvArguments(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var args = new List<string>(environment.Count * 2);
        foreach (var kvp in environment)
        {
            args.Add("-e");
            args.Add(kvp.Key);
        }

        return args;
    }

    private static string FormatCacheMaxMegabytes(int megabytes)
    {
        if (megabytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(megabytes),
                megabytes,
                "GdalWorker:Hardening:CacheMaxMegabytes must be positive.");
        }

        return megabytes.ToString(CultureInfo.InvariantCulture);
    }
}
