// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit;

// An S3-compatible endpoint the caller already runs (for example the AWS Emulator) that replaces
// the LocalStack container for the Emulators collection.
internal sealed record ExternalS3Endpoint(Uri ServiceUrl, string AccessKey, string SecretKey)
{
    internal const string ServiceUrlEnv = "HONUA_TEST_S3_EXTERNAL_SERVICE_URL";
    internal const string AccessKeyEnv = "HONUA_TEST_S3_EXTERNAL_ACCESS_KEY";
    internal const string SecretKeyEnv = "HONUA_TEST_S3_EXTERNAL_SECRET_KEY";

    // Null when no external endpoint is configured; a partial or malformed configuration throws so a
    // run can never pass against the wrong backend.
    internal static ExternalS3Endpoint? FromEnvironment(Func<string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var serviceUrl = lookup(ServiceUrlEnv);
        var accessKey = lookup(AccessKeyEnv);
        var secretKey = lookup(SecretKeyEnv);

        if (string.IsNullOrWhiteSpace(serviceUrl))
        {
            if (!string.IsNullOrWhiteSpace(accessKey) || !string.IsNullOrWhiteSpace(secretKey))
            {
                throw new InvalidOperationException($"{AccessKeyEnv} and {SecretKeyEnv} require {ServiceUrlEnv}.");
            }

            return null;
        }

        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{ServiceUrlEnv} must be an absolute http or https URL.");
        }

        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            throw new InvalidOperationException($"{ServiceUrlEnv} requires {AccessKeyEnv} and {SecretKeyEnv}.");
        }

        return new ExternalS3Endpoint(uri, accessKey, secretKey);
    }
}
