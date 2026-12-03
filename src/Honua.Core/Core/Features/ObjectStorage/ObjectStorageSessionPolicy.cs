// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Honua.Core.Features.ObjectStorage;

// The inline policy passed with every AssumeRole. The effective session is the intersection of the
// customer role and this document, so a role broader than one bucket prefix is still read-only on it.
// kms:Decrypt lets the session read objects encrypted with a customer managed key (SSE-KMS): only through
// S3 in the bucket's region and only for this bucket's objects; the role must still be allowed the key.
public static class ObjectStorageSessionPolicy
{
    public const int DurationSeconds = 900;

    public static string Build(ObjectStorageConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var (bucket, prefix, region) = (connection.Bucket, connection.Prefix, connection.Region);
        if (!ObjectStoragePolicy.IsValidBucketName(bucket)
            || !string.Equals(ObjectStoragePolicy.NormalizePrefix(prefix), prefix, StringComparison.Ordinal)
            || !ObjectStoragePolicy.IsKnownRegion(region))
        {
            throw new ArgumentException("The bucket, prefix or region is not a validated connection value.", nameof(connection));
        }

        using var buffer = new MemoryStream();
        // STS caps the policy at 2,048 characters; escaping non-ASCII prefixes as \uXXXX would overrun it.
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("Version", "2012-10-17");
            writer.WriteStartArray("Statement");
            WriteStatement(writer, new Statement("ReadObjects", "s3:GetObject", $"arn:aws:s3:::{bucket}/{prefix}*"));
            WriteListStatement(writer, bucket, prefix);
            WriteStatement(writer, new Statement("BucketLocation", "s3:GetBucketLocation", $"arn:aws:s3:::{bucket}"));
            WriteStatement(writer, new Statement("BucketRequestPayment", "s3:GetBucketRequestPayment", $"arn:aws:s3:::{bucket}"));
            WriteDecryptStatement(writer, connection);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteStatement(Utf8JsonWriter writer, Statement statement)
    {
        writer.WriteStartObject();
        writer.WriteString("Sid", statement.Sid);
        writer.WriteString("Effect", "Allow");
        writer.WriteString("Action", statement.Action);
        writer.WriteString("Resource", statement.Resource);
        writer.WriteEndObject();
    }

    private sealed record Statement(string Sid, string Action, string Resource);

    private static void WriteListStatement(Utf8JsonWriter writer, string bucket, string prefix)
    {
        writer.WriteStartObject();
        writer.WriteString("Sid", "ListPrefix");
        writer.WriteString("Effect", "Allow");
        writer.WriteString("Action", "s3:ListBucket");
        writer.WriteString("Resource", $"arn:aws:s3:::{bucket}");
        writer.WriteStartObject("Condition");
        writer.WriteStartObject("StringLike");
        writer.WriteStartArray("s3:prefix");
        writer.WriteStringValue(prefix + "*");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    // S3 binds the object ARN as the encryption context, or the bucket ARN when the bucket uses an S3 Bucket Key.
    // The object statements already confine reads to the prefix, so the context names only the bucket and keeps the policy short.
    private static void WriteDecryptStatement(Utf8JsonWriter writer, ObjectStorageConnection connection)
    {
        writer.WriteStartObject();
        writer.WriteString("Sid", "DecryptObjectsThroughS3");
        writer.WriteString("Effect", "Allow");
        writer.WriteString("Action", "kms:Decrypt");
        writer.WriteString("Resource", $"arn:aws:kms:{connection.Region}:*:key/*");
        writer.WriteStartObject("Condition");
        writer.WriteStartObject("StringEquals");
        writer.WriteString("kms:ViaService", $"s3.{connection.Region}.amazonaws.com");
        writer.WriteEndObject();
        writer.WriteStartObject("StringLike");
        writer.WriteStartArray("kms:EncryptionContext:aws:s3:arn");
        writer.WriteStringValue($"arn:aws:s3:::{connection.Bucket}");
        writer.WriteStringValue($"arn:aws:s3:::{connection.Bucket}/*");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
