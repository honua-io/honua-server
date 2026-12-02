// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using Honua.Core.Configuration;
using Honua.Core.Features.Assets;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Tasks;

internal sealed record StagedPhotoUpload
{
    public required string ServiceId { get; init; }
    public required Guid ProfileId { get; init; }
    public required string AssetId { get; init; }
    public required long ExpectedSizeBytes { get; init; }
    public required string ExpectedSha256 { get; init; }
    public required IFormFile File { get; init; }
}

internal sealed record ValidatedPhotoContent
{
    public required string Filename { get; init; }
    public required string ContentType { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required byte[] Bytes { get; init; }
}

internal sealed class WorkTaskRequestPhotoPolicy(
    IOptions<LimitsOptions> limits,
    IOptions<WorkTaskRequestPhotoOptions> photoOptions)
{
    private const int MaxAssetIdLength = 200;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public long MaxBytes => Math.Min(limits.Value.Attachments.MaxAttachmentSize, FileUploadSecurity.MaxSecurityScanSize);

    public int MaxPhotosPerRequest => Math.Clamp(
        photoOptions.Value.MaxPhotosPerRequest ?? limits.Value.Attachments.MaxAttachmentsPerFeature,
        1,
        limits.Value.Attachments.MaxAttachmentsPerFeature);

    public long MaxBytesPerRequest => Math.Min(
        photoOptions.Value.MaxBytesPerRequest ?? limits.Value.Attachments.MaxTotalAttachmentSize,
        limits.Value.Attachments.MaxTotalAttachmentSize);

    public int MaxStagedPhotosPerPrincipal => Math.Max(
        1,
        photoOptions.Value.MaxStagedPhotosPerPrincipal ?? Math.Max(MaxPhotosPerRequest * 4, 20));

    public long MaxStagedBytesPerPrincipal => Math.Max(
        1,
        photoOptions.Value.MaxStagedBytesPerPrincipal ?? Math.Max(MaxBytesPerRequest * 2, 100L * 1024 * 1024));

    public TimeSpan StagingLifetime => photoOptions.Value.StagingLifetime > TimeSpan.Zero
        ? photoOptions.Value.StagingLifetime
        : TimeSpan.FromHours(24);

    public WorkTaskRequestPhotoLimits CreateLimits(long configurationGeneration) => new()
    {
        ConfigurationGeneration = configurationGeneration,
        MaxPhotosPerRequest = MaxPhotosPerRequest,
        MaxBytesPerRequest = MaxBytesPerRequest,
        MaxStagedPhotosPerPrincipal = MaxStagedPhotosPerPrincipal,
        MaxStagedBytesPerPrincipal = MaxStagedBytesPerPrincipal,
    };

    public AssetFieldError? ValidateCreatePhotoIds(WorkTaskCreateRequest request)
    {
        var ids = request.RequestPhotoIds;
        if (ids is null || ids.Length == 0)
        {
            return null;
        }

        if (request.Type != WorkTaskType.Request)
        {
            return new AssetFieldError("requestPhotoIds", "Only request tasks accept staged photos at creation.");
        }

        if (request.ProfileId is null || string.IsNullOrWhiteSpace(request.AssetId))
        {
            return new AssetFieldError("requestPhotoIds", "Staged request photos require an asset reference.");
        }

        if (ids.Length > MaxPhotosPerRequest)
        {
            return new AssetFieldError("requestPhotoIds", $"At most {MaxPhotosPerRequest} photos may be attached to one request.");
        }

        if (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
        {
            return new AssetFieldError("requestPhotoIds", "requestPhotoIds must contain unique, non-empty UUIDs.");
        }

        return null;
    }

    public async Task<(StagedPhotoUpload? Upload, AssetFieldError? Error)> ReadUploadAsync(HttpContext context)
    {
        var bodyLimit = MaxBytes + 65536;
        if (!context.Request.HasFormContentType || context.Request.ContentLength > bodyLimit)
        {
            return (null, new AssetFieldError("file", "A multipart/form-data photo upload within the size limit is required."));
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
        {
            body.MaxRequestBodySize = bodyLimit;
        }

        context.Features.Set<IFormFeature>(new FormFeature(context.Request, new FormOptions
        {
            MultipartBodyLengthLimit = MaxBytes + 4096,
            ValueLengthLimit = 256,
            ValueCountLimit = 8,
            MultipartHeadersCountLimit = 16,
            MultipartHeadersLengthLimit = 4096,
        }));

        try
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            return ParseForm(form);
        }
        catch (InvalidDataException)
        {
            return (null, new AssetFieldError("file", "The multipart photo upload is malformed or incomplete."));
        }
        catch (BadHttpRequestException)
        {
            return (null, new AssetFieldError("file", "The photo upload was interrupted or exceeds the size limit."));
        }
    }

    public async Task<(ValidatedPhotoContent? Content, AssetFieldError? Error)> ValidateContentAsync(
        StagedPhotoUpload upload,
        CancellationToken cancellationToken)
    {
        var file = upload.File;
        var security = await FileUploadSecurity.ValidateFileAsync(file, MaxBytes, cancellationToken).ConfigureAwait(false);
        if (!security.IsValid)
        {
            return (null, new AssetFieldError("file", security.ErrorMessage ?? "The uploaded photo failed security validation."));
        }

        var contentType = NormalizeContentType(file.ContentType);
        var filename = FileUploadSecurity.SanitizeFileName(file.FileName);
        if (!IsSupportedPhotoType(contentType, filename))
        {
            return (null, new AssetFieldError("file", "Only JPEG (.jpg, .jpeg) and PNG (.png) photo uploads with matching media type are supported."));
        }

        var (bytes, sha256, readError) = await ReadAndHashAsync(file, cancellationToken).ConfigureAwait(false);
        if (readError is not null)
        {
            return (null, readError);
        }

        return VerifyPhotoIntegrity(upload, (filename, contentType, bytes!, sha256!));
    }

    private static (ValidatedPhotoContent? Content, AssetFieldError? Error) VerifyPhotoIntegrity(
        StagedPhotoUpload upload,
        (string Filename, string ContentType, byte[] Bytes, string Sha256) actual)
    {
        if (actual.Bytes.Length != upload.ExpectedSizeBytes)
        {
            return (null, new AssetFieldError("expectedSizeBytes", "The uploaded photo byte count does not match expectedSizeBytes."));
        }

        if (!string.Equals(actual.Sha256, upload.ExpectedSha256, StringComparison.Ordinal))
        {
            return (null, new AssetFieldError("sha256", "The uploaded photo content does not match the declared SHA-256 digest."));
        }

        if (!MatchesImageMagicBytes(actual.Bytes, actual.ContentType))
        {
            return (null, new AssetFieldError("file", "The uploaded bytes are not a valid image matching the declared media type."));
        }

        return (new ValidatedPhotoContent
        {
            Filename = actual.Filename,
            ContentType = actual.ContentType,
            SizeBytes = actual.Bytes.Length,
            Sha256 = actual.Sha256,
            Bytes = actual.Bytes,
        }, null);
    }

    public static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != 64)
        {
            return null;
        }

        foreach (var ch in trimmed)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return null;
            }
        }

        return trimmed.ToLowerInvariant();
    }

    public static bool MatchesImageMagicBytes(ReadOnlySpan<byte> bytes, string contentType)
        => contentType switch
        {
            "image/jpeg" => bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            "image/png" => bytes.Length >= 24
                && bytes[..8].SequenceEqual(PngSignature)
                && bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R',
            _ => false,
        };

    private (StagedPhotoUpload? Upload, AssetFieldError? Error) ParseForm(IFormCollection form)
    {
        if (form.Count != 5 || form.Files.Count != 1)
        {
            return (null, new AssetFieldError("file", "Expected serviceId, profileId, assetId, expectedSizeBytes, sha256 and one photo file."));
        }

        var serviceId = SingleValue(form, "serviceId");
        var profileId = ParseGuid(SingleValue(form, "profileId"));
        var assetId = SingleValue(form, "assetId");
        var expectedSize = ParseSize(SingleValue(form, "expectedSizeBytes"));
        var sha256 = NormalizeSha256(SingleValue(form, "sha256"));
        if (ValidateFormFields((serviceId, profileId, assetId), (expectedSize, sha256)) is { } error)
        {
            return (null, error);
        }

        return (new StagedPhotoUpload
        {
            ServiceId = serviceId!,
            ProfileId = profileId!.Value,
            AssetId = assetId!,
            ExpectedSizeBytes = expectedSize!.Value,
            ExpectedSha256 = sha256!,
            File = form.Files[0],
        }, null);
    }

    private AssetFieldError? ValidateFormFields(
        (string? ServiceId, Guid? ProfileId, string? AssetId) target,
        (long? ExpectedSize, string? Sha256) integrity)
    {
        if (target.ServiceId is null)
        {
            return new AssetFieldError("serviceId", "serviceId is required.");
        }

        if (target.ProfileId is null)
        {
            return new AssetFieldError("profileId", "profileId must be a non-empty UUID.");
        }

        if (target.AssetId is null || target.AssetId.Length > MaxAssetIdLength)
        {
            return new AssetFieldError("assetId", $"assetId is required and at most {MaxAssetIdLength} characters.");
        }

        if (integrity.ExpectedSize is null)
        {
            return new AssetFieldError("expectedSizeBytes", $"expectedSizeBytes must be between 1 and {MaxBytes}.");
        }

        return integrity.Sha256 is null
            ? new AssetFieldError("sha256", "sha256 must be a 64-character hexadecimal SHA-256 digest.")
            : null;
    }

    private static Guid? ParseGuid(string? value)
        => value is not null && Guid.TryParse(value, out var parsed) && parsed != Guid.Empty ? parsed : null;

    private long? ParseSize(string? value)
        => value is not null
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0 && parsed <= MaxBytes
            ? parsed
            : null;

    private async Task<(byte[]? Bytes, string? Sha256, AssetFieldError? Error)> ReadAndHashAsync(
        IFormFile file,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(file.Length > 0 && file.Length <= MaxBytes ? (int)file.Length : 0);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = file.OpenReadStream();
        var chunk = new byte[16384];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > MaxBytes)
            {
                return (null, null, new AssetFieldError("file", $"Photo exceeds maximum allowed size of {MaxBytes} bytes."));
            }

            buffer.Write(chunk, 0, read);
            hasher.AppendData(chunk, 0, read);
        }

        if (total == 0)
        {
            return (null, null, new AssetFieldError("file", "Photo content cannot be empty."));
        }

        return (buffer.ToArray(), Convert.ToHexStringLower(hasher.GetHashAndReset()), null);
    }

    private static string? SingleValue(IFormCollection form, string key)
    {
        if (!form.TryGetValue(key, out var values) || values.Count != 1)
        {
            return null;
        }

        var value = values[0]?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static string NormalizeContentType(string? contentType)
        => string.IsNullOrWhiteSpace(contentType)
            ? string.Empty
            : contentType.Split(';', 2)[0].Trim().ToLowerInvariant();

    private static bool IsSupportedPhotoType(string contentType, string filename)
    {
        var extension = Path.GetExtension(filename).ToLowerInvariant();
        return (contentType == "image/jpeg" && extension is ".jpg" or ".jpeg")
            || (contentType == "image/png" && extension == ".png");
    }
}
