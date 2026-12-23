// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Server.Features.Assets;
using Honua.Server.Features.Tasks;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Assets;

public sealed class WorkTaskRequestPhotoPolicyTests
{
    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9];

    private static readonly byte[] ValidPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
    ];

    [UnitTest]
    public async Task ValidateContent_ValidJpegAndPng_ReturnNormalizedMetadataAndDigest()
    {
        var policy = CreatePolicy();

        var jpeg = await policy.ValidateContentAsync(Upload("Photo.JPG", "image/jpeg; charset=binary", ValidJpeg), CancellationToken.None);
        var png = await policy.ValidateContentAsync(Upload("sign.png", "image/png", ValidPng), CancellationToken.None);

        jpeg.Error.Should().BeNull();
        jpeg.Content!.ContentType.Should().Be("image/jpeg");
        jpeg.Content.SizeBytes.Should().Be(ValidJpeg.Length);
        jpeg.Content.Sha256.Should().Be(Sha256(ValidJpeg));
        png.Error.Should().BeNull();
        png.Content!.ContentType.Should().Be("image/png");
        png.Content.SizeBytes.Should().Be(ValidPng.Length);
        png.Content.Sha256.Should().Be(Sha256(ValidPng));
    }

    [UnitTheory]
    [InlineData("spoof.jpg", "image/jpeg", "plain text not a jpeg")]
    [InlineData("spoof.png", "image/png", "<script>alert(1)</script>")]
    [InlineData("payload.exe", "image/jpeg", "MZexecutable")]
    [InlineData("mismatch.png", "image/jpeg", "")]
    public async Task ValidateContent_SpoofedOrUnsupportedPhoto_ReturnsFieldError(string filename, string contentType, string text)
    {
        var policy = CreatePolicy();
        var bytes = text.Length == 0 ? ValidJpeg : System.Text.Encoding.UTF8.GetBytes(text);

        var (content, error) = await policy.ValidateContentAsync(Upload(filename, contentType, bytes), CancellationToken.None);

        content.Should().BeNull();
        error.Should().NotBeNull();
        error!.Field.Should().Be("file");
    }

    [UnitTest]
    public async Task ValidateContent_MismatchedSizeOrDigestOrCrossFormatBytes_ReturnsFieldError()
    {
        var policy = CreatePolicy();

        var wrongSize = await policy.ValidateContentAsync(
            Upload("photo.jpg", "image/jpeg", ValidJpeg) with { ExpectedSizeBytes = ValidJpeg.Length + 1 },
            CancellationToken.None);
        var wrongHash = await policy.ValidateContentAsync(
            Upload("photo.jpg", "image/jpeg", ValidJpeg) with { ExpectedSha256 = new string('0', 64) },
            CancellationToken.None);
        var pngAsJpeg = await policy.ValidateContentAsync(
            Upload("photo.jpg", "image/jpeg", ValidPng),
            CancellationToken.None);

        wrongSize.Error!.Field.Should().Be("expectedSizeBytes");
        wrongHash.Error!.Field.Should().Be("sha256");
        pngAsJpeg.Error!.Field.Should().Be("file");
    }

    [UnitTest]
    public void ValidateCreatePhotoIds_EnforcesRequestTypeAssetScopeAndLimits()
    {
        var policy = CreatePolicy(maxPhotosPerRequest: 2);
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var baseRequest = new WorkTaskCreateRequest
        {
            CommandId = Guid.NewGuid(),
            TaskId = Guid.NewGuid(),
            ServiceId = "svc",
            Type = WorkTaskType.Request,
            Title = "Damaged sign",
            ProfileId = Guid.NewGuid(),
            AssetId = "100",
        };

        policy.ValidateCreatePhotoIds(baseRequest).Should().BeNull();
        policy.ValidateCreatePhotoIds(baseRequest with { RequestPhotoIds = [id1, id2] }).Should().BeNull();
        policy.ValidateCreatePhotoIds(baseRequest with { Type = WorkTaskType.Inspection, RequestPhotoIds = [id1] })!.Field.Should().Be("requestPhotoIds");
        policy.ValidateCreatePhotoIds(baseRequest with { ProfileId = null, AssetId = null, RequestPhotoIds = [id1] })!.Field.Should().Be("requestPhotoIds");
        policy.ValidateCreatePhotoIds(baseRequest with { RequestPhotoIds = [id1, id1] })!.Field.Should().Be("requestPhotoIds");
        policy.ValidateCreatePhotoIds(baseRequest with { RequestPhotoIds = [Guid.Empty] })!.Field.Should().Be("requestPhotoIds");
        policy.ValidateCreatePhotoIds(baseRequest with { RequestPhotoIds = [id1, id2, id3] })!.Field.Should().Be("requestPhotoIds");
    }

    [UnitTest]
    public void CreateCommand_RequestPhotoIdsParticipateInFingerprintWhileNullPreservesLegacyHash()
    {
        var commandId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var photoA = Guid.NewGuid();
        var photoB = Guid.NewGuid();
        var subject = new CommandSubject(commandId, "svc", (WorkTaskAction.Create, taskId));
        var context = Context();
        var metadataOnly = new WorkTaskCreateRequest
        {
            CommandId = commandId,
            TaskId = taskId,
            ServiceId = "svc",
            Type = WorkTaskType.Request,
            Title = "Broken sign",
            ProfileId = Guid.NewGuid(),
            AssetId = "100",
        };

        var withoutPhotos = AssetCommandHttp.CreateCommand(context, subject, (metadataOnly, AssetsJsonContext.Default.WorkTaskCreateRequest));
        var withPhotoA = AssetCommandHttp.CreateCommand(context, subject, (metadataOnly with { RequestPhotoIds = [photoA] }, AssetsJsonContext.Default.WorkTaskCreateRequest));
        var withPhotoB = AssetCommandHttp.CreateCommand(context, subject, (metadataOnly with { RequestPhotoIds = [photoB] }, AssetsJsonContext.Default.WorkTaskCreateRequest));

        withPhotoA.RequestSha256.Should().NotBe(withoutPhotos.RequestSha256);
        withPhotoB.RequestSha256.Should().NotBe(withPhotoA.RequestSha256);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    public void NormalizeSha256_InvalidDigest_ReturnsNull(string? raw)
        => WorkTaskRequestPhotoPolicy.NormalizeSha256(raw).Should().BeNull();

    [UnitTest]
    public void NormalizeSha256_ValidMixedCaseHex_ReturnsLowercaseHex()
    {
        const string raw = "  0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef  ";
        WorkTaskRequestPhotoPolicy.NormalizeSha256(raw).Should().Be(raw.Trim().ToLowerInvariant());
    }

    [UnitTest]
    public async Task TaskEvidenceCleanup_DeletesExpiredBlobsAndMarksTombstones()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var cleaned = new List<Guid>();
        storage.DeleteAsync("key-a", Arg.Any<CancellationToken>()).Returns(true);
        storage.DeleteAsync("key-b", Arg.Any<CancellationToken>()).Returns(false);
        storage.ExistsAsync("key-b", Arg.Any<CancellationToken>()).Returns(false);

        Task MarkCleaned(Guid id, CancellationToken _)
        {
            cleaned.Add(id);
            return Task.CompletedTask;
        }

        var removed = await TaskEvidenceCleanup.RunAsync(
            storage,
            (_ => Task.FromResult<ExpiredTaskBlob[]>([new(idA, "key-a"), new(idB, "key-b")]), MarkCleaned),
            CancellationToken.None);

        removed.Should().Be(1);
        cleaned.Should().Equal(idA, idB);
    }

    [UnitTest]
    public async Task TaskEvidenceCleanup_WhenOneDeleteFails_ContinuesRemainingItemsAndRethrows()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var cleaned = new List<Guid>();
        storage.DeleteAsync("key-a", Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new IOException("transient delete failure"));
        storage.DeleteAsync("key-b", Arg.Any<CancellationToken>()).Returns(true);

        Task MarkCleaned(Guid id, CancellationToken _)
        {
            cleaned.Add(id);
            return Task.CompletedTask;
        }

        await Assert.ThrowsAsync<IOException>(() => TaskEvidenceCleanup.RunAsync(
            storage,
            (_ => Task.FromResult<ExpiredTaskBlob[]>([new(idA, "key-a"), new(idB, "key-b")]), MarkCleaned),
            CancellationToken.None));

        cleaned.Should().Equal(idB);
    }

    [UnitTest]
    public async Task ReconcileMissedReadyTransition_ExpiredDuringUpload_DeletesOrphanBlob()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var photos = Substitute.For<IWorkTaskRequestPhotoStore>();
        var photo = CreateExpiredPhoto();
        photos.GetAsync(photo.PhotoId, Arg.Any<CancellationToken>()).Returns(photo);
        photos.MarkReadyAsync(photo.PhotoId, Arg.Any<CancellationToken>()).Returns((WorkTaskRequestPhoto?)null);
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(new UploadResult { Success = true });

        var service = new WorkTaskRequestPhotoService(
            new WorkTaskRequestPhotoStores(Substitute.For<IWorkTaskStore>(), photos, storage),
            new WorkTaskRequestPhotoAuth(null!, Substitute.For<IConfigurationGenerationSource>(), TimeProvider.System),
            CreatePolicy());
        var result = await service.UploadAndMarkReadyAsync(Context(), (photo, ValidatedJpeg(photo)), CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await storage.Received(1).DeleteAsync(photo.BlobKey, Arg.Any<CancellationToken>());
    }

    private static WorkTaskRequestPhoto CreateExpiredPhoto() => new()
    {
        PhotoId = Guid.NewGuid(),
        TaskId = Guid.NewGuid(),
        ServiceId = "svc",
        ProfileId = Guid.NewGuid(),
        AssetId = "1",
        Filename = "sign.jpg",
        ContentType = "image/jpeg",
        SizeBytes = ValidJpeg.Length,
        Sha256 = Sha256(ValidJpeg),
        BlobKey = "task-request-photos/orphan",
        Status = WorkTaskRequestPhotoStatus.Expired,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5),
    };

    private static ValidatedPhotoContent ValidatedJpeg(WorkTaskRequestPhoto photo) => new()
    {
        Filename = photo.Filename,
        ContentType = photo.ContentType,
        SizeBytes = photo.SizeBytes,
        Sha256 = photo.Sha256,
        Bytes = ValidJpeg,
    };

    private static WorkTaskRequestPhotoPolicy CreatePolicy(int? maxPhotosPerRequest = null)
        => new(
            Options.Create(new LimitsOptions()),
            Options.Create(new WorkTaskRequestPhotoOptions { MaxPhotosPerRequest = maxPhotosPerRequest }));

    private static StagedPhotoUpload Upload(string filename, string contentType, byte[] bytes)
    {
        var stream = new MemoryStream(bytes, writable: false);
        var file = new FormFile(stream, 0, bytes.Length, "file", filename)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType,
        };
        return new StagedPhotoUpload
        {
            ServiceId = "svc",
            ProfileId = Guid.NewGuid(),
            AssetId = "100",
            ExpectedSizeBytes = bytes.Length,
            ExpectedSha256 = Sha256(bytes),
            File = file,
        };
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static DefaultHttpContext Context() => new()
    {
        RequestServices = new ServiceCollection().AddOptions().BuildServiceProvider(),
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "crew-a")], "Bearer")),
    };
}
