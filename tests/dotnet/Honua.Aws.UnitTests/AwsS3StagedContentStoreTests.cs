// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Aws.UnitTests;

public sealed class AwsS3StagedContentStoreTests
{
    private const string Bucket = "staged-bucket";
    private const string KeyPrefix = "tenant-a";
    private const string AccessKeyId = "AKIAEXAMPLEKEY000000";
    private const int S3PartBytes = 16 * 1024 * 1024;

    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly InMemoryS3 _s3 = new();
    private readonly RecordingLogger<AwsS3StagedContentStore> _logger = new();
    private readonly AwsS3StagedContentStore _store;

    public AwsS3StagedContentStoreTests() => _store = NewStore(new StagedUploadOptions());

    private string SessionPrefix => $"{KeyPrefix}/staged-uploads/{_sessionId:N}/";

    [UnitTheory]
    [InlineData("../other/content")]
    [InlineData("content.0123456789abcdef0123456789abcdef")]
    [InlineData("content.0123456789abcdef0123456789abcdef@")]
    [InlineData("part-0.0123456789abcdef0123456789abcdef@etag")]
    [InlineData("content.0123456789abcdef0123456789abcdef@etag/../../x")]
    [InlineData("content.0123456789abcdef0123456789abcdef@etag\n")]
    [InlineData("")]
    public async Task StorageKey_NotWrittenByTheStore_IsRefused(string storageKey)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _store.OpenReadAsync(_sessionId, storageKey));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.DeleteAsync(_sessionId, storageKey));
    }

    [UnitTest]
    public async Task WritePart_NewAttempt_PutsAnEncryptedObjectThatNeverReplacesAnother()
    {
        PutObjectRequest? sent = null;
        _s3.Client.When(client => client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>()))
            .Do(call => sent = call.Arg<PutObjectRequest>());

        var written = await WritePartAsync(1, "abcd"u8.ToArray());

        Assert.NotNull(sent);
        Assert.Equal(Bucket, sent.BucketName);
        Assert.StartsWith(SessionPrefix + "part-1.", sent.Key, StringComparison.Ordinal);
        Assert.Equal("*", sent.IfNoneMatch);
        Assert.Equal(4L, sent.Headers.ContentLength);
        Assert.Equal(ServerSideEncryptionMethod.AES256, sent.ServerSideEncryptionMethod);
        Assert.Equal(SHA256.HashData("abcd"u8), written.Sha256);
        Assert.Equal(sent.Key[SessionPrefix.Length..], S3StagedObjectKey.Parse(written.StorageKey).Name);
    }

    [UnitTest]
    public async Task WritePart_Throttled_IsStorageUnavailable()
    {
        _s3.Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PutObjectResponse>(InMemoryS3.Failure("SlowDown", HttpStatusCode.ServiceUnavailable)));

        await ShouldFailAsync(() => WritePartAsync(1, "abcd"u8.ToArray()), StagedUploadFailure.StorageUnavailable);
        Assert.Contains(_logger.Messages, message => message.Contains("SlowDown", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task WritePart_NetworkFailure_IsStorageUnavailable()
    {
        _s3.Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PutObjectResponse>(new HttpRequestException("connection reset")));

        await ShouldFailAsync(() => WritePartAsync(1, "abcd"u8.ToArray()), StagedUploadFailure.StorageUnavailable);
    }

    [UnitTest]
    public async Task WritePart_ShortBodyWrappedByTheS3Client_IsASizeMismatch()
    {
        SendBodyThroughAWrappingClient();

        await ShouldFailAsync(() => WritePartAsync(1, "abc"u8.ToArray(), declaredBytes: 4), StagedUploadFailure.SizeMismatch);
        Assert.Empty(_s3.ObjectKeys);
    }

    [UnitTest]
    public async Task WritePart_ClientDisconnectWrappedByTheS3Client_SurfacesTheDisconnect()
    {
        SendBodyThroughAWrappingClient();

        await Assert.ThrowsAsync<BadHttpRequestException>(() => _store.WritePartAsync(
            _sessionId, new StagedPartContent(1, 4, new DisconnectingStream())));
    }

    [UnitTest]
    public async Task WritePart_CallerCancelled_IsNotAStorageFailure()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _s3.Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PutObjectResponse>(new OperationCanceledException(cancelled.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.WritePartAsync(
            _sessionId, new StagedPartContent(1, 4, new MemoryStream("abcd"u8.ToArray())), cancelled.Token));
    }

    [UnitTest]
    public async Task Assemble_SmallFile_IsOneEncryptedConditionalPut()
    {
        var parts = await WritePartsAsync("abcd"u8.ToArray(), "ef"u8.ToArray());

        var joined = await _store.AssembleAsync(_sessionId, parts);

        Assert.Equal(SHA256.HashData("abcdef"u8), joined.Sha256);
        Assert.Equal(6, joined.SizeBytes);
        Assert.Equal("abcdef"u8.ToArray(), await ReadAsync(joined.StorageKey));
        Assert.Empty(_s3.SentParts);
    }

    [UnitTest]
    public async Task Assemble_LargerThanOneS3Part_MapsBytesToFixedS3Parts()
    {
        var clientParts = Enumerable.Range(0, 3).Select(index => Filled(7 * 1024 * 1024, (byte)(index + 1))).ToArray();
        var parts = await WritePartsAsync(clientParts);
        var whole = clientParts.SelectMany(part => part).ToArray();

        var joined = await _store.AssembleAsync(_sessionId, parts);

        Assert.Equal(SHA256.HashData(whole), joined.Sha256);
        Assert.Equal(new[] { 1, 2 }, _s3.SentParts.Select(part => part.PartNumber!.Value));
        Assert.Equal(new long[] { S3PartBytes, whole.Length - S3PartBytes }, _s3.SentParts.Select(part => part.PartSize!.Value));
        Assert.Equal(whole, await ReadAsync(joined.StorageKey));
        Assert.Empty(_s3.OpenUploadIds);
    }

    [UnitTest]
    public async Task Assemble_PartReplacedAfterItWasAcknowledged_IsContentLost()
    {
        var parts = await WritePartsAsync("abcd"u8.ToArray(), "ef"u8.ToArray());
        _s3.Replace(SessionPrefix + S3StagedObjectKey.Parse(parts[1].StorageKey).Name, "zz"u8.ToArray());

        await ShouldFailAsync(() => _store.AssembleAsync(_sessionId, parts), StagedUploadFailure.ContentLost);
        Assert.DoesNotContain(_s3.ObjectKeys, key => key.Contains("/content.", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Assemble_UploadAbortedUnderneath_IsStorageUnavailableAndLeavesNoUpload()
    {
        var parts = await WritePartsAsync(Filled(S3PartBytes, 1), Filled(1024, 2));
        _s3.Client.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CompleteMultipartUploadResponse>(InMemoryS3.Failure("NoSuchUpload", HttpStatusCode.NotFound)));

        await ShouldFailAsync(() => _store.AssembleAsync(_sessionId, parts), StagedUploadFailure.StorageUnavailable);

        Assert.Empty(_s3.OpenUploadIds);
        Assert.DoesNotContain(_s3.ObjectKeys, key => key.Contains("/content.", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Assemble_FailedUploadPart_AbortsTheMultipartUpload()
    {
        var parts = await WritePartsAsync(Filled(S3PartBytes, 1), Filled(1024, 2));
        _s3.Client.UploadPartAsync(Arg.Any<UploadPartRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<UploadPartResponse>(InMemoryS3.Failure("SlowDown", HttpStatusCode.ServiceUnavailable)));

        await ShouldFailAsync(() => _store.AssembleAsync(_sessionId, parts), StagedUploadFailure.StorageUnavailable);

        Assert.Empty(_s3.OpenUploadIds);
        await _s3.Client.Received(1).AbortMultipartUploadAsync(
            Arg.Is<AbortMultipartUploadRequest>(request => request.Key.StartsWith(SessionPrefix + "content.", StringComparison.Ordinal)),
            CancellationToken.None);
    }

    [UnitTest]
    public async Task OpenRead_ObjectReplacedOutOfBand_IsContentLost()
    {
        var part = await WritePartAsync(1, "abcd"u8.ToArray());
        _s3.Replace(SessionPrefix + S3StagedObjectKey.Parse(part.StorageKey).Name, "evil"u8.ToArray());

        await ShouldFailAsync(() => ReadAsync(part.StorageKey), StagedUploadFailure.ContentLost);
        await _s3.Client.Received().GetObjectAsync(
            Arg.Is<GetObjectRequest>(request => request.EtagToMatch == S3StagedObjectKey.Parse(part.StorageKey).QuotedETag),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task DeleteAllExcept_ManyObjectsAndCrashedUploads_KeepsOnlyThePublishedContent()
    {
        var parts = await WritePartsAsync(Enumerable.Range(0, 5).Select(index => Filled(8, (byte)index)).ToArray());
        var published = await _store.AssembleAsync(_sessionId, parts);
        var abandoned = Enumerable.Range(0, 3).Select(_ => _s3.StartUpload(SessionPrefix + S3StagedObjectKey.NewName("content"))).ToList();
        var otherSession = _s3.StartUpload($"{KeyPrefix}/staged-uploads/{Guid.NewGuid():N}/content.x");

        await _store.DeleteAllExceptAsync(_sessionId, published.StorageKey);

        Assert.Equal(new[] { SessionPrefix + S3StagedObjectKey.Parse(published.StorageKey).Name }, _s3.ObjectKeys);
        Assert.Equal(new[] { otherSession }, _s3.OpenUploadIds);
        Assert.All(abandoned, uploadId => Assert.DoesNotContain(uploadId, _s3.OpenUploadIds));
    }

    [UnitTest]
    public async Task DeleteAll_RepeatedOrAfterAnotherCleanup_Succeeds()
    {
        await WritePartsAsync("abcd"u8.ToArray());
        var uploadId = _s3.StartUpload(SessionPrefix + S3StagedObjectKey.NewName("content"));
        _s3.Client.ListMultipartUploadsAsync(Arg.Any<ListMultipartUploadsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListMultipartUploadsResponse
            {
                MultipartUploads = [new MultipartUpload { Key = SessionPrefix + "content.x", UploadId = "already-gone" }, new MultipartUpload { Key = SessionPrefix + "content.y", UploadId = uploadId }],
            });

        await _store.DeleteAllAsync(_sessionId);
        await _store.DeleteAllAsync(_sessionId);

        Assert.Empty(_s3.ObjectKeys);
        Assert.Empty(_s3.OpenUploadIds);
    }

    [UnitTest]
    public async Task OpenRead_ObjectDeletedOutOfBand_IsContentLost()
    {
        var part = await WritePartAsync(1, "abcd"u8.ToArray());
        await _store.DeleteAsync(_sessionId, part.StorageKey);

        await ShouldFailAsync(() => ReadAsync(part.StorageKey), StagedUploadFailure.ContentLost);
    }

    [UnitTheory]
    [InlineData(AccessKeyId, "secret")]
    [InlineData(AccessKeyId, null)]
    [InlineData(null, "secret")]
    public void Constructor_StaticKeysForAws_AreRefused(string? accessKeyId, string? secretAccessKey)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => NewStore(new AwsS3Options
        {
            BucketName = Bucket,
            Region = "us-west-2",
            AccessKeyId = accessKeyId,
            SecretAccessKey = secretAccessKey,
        }));

        Assert.DoesNotContain(AccessKeyId, failure.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void Constructor_StaticKeysForAnS3CompatibleEndpoint_AreAccepted()
    {
        var store = NewStore(new AwsS3Options
        {
            BucketName = Bucket,
            Region = "us-west-2",
            ServiceUrl = "http://s3.example.test:9000",
            ForcePathStyle = true,
            AccessKeyId = AccessKeyId,
            SecretAccessKey = "secret",
        });

        Assert.NotNull(store);
    }

    [UnitTest]
    public void Constructor_MaximumFileBeyondOneMultipartUpload_Fails()
    {
        Assert.Throws<InvalidOperationException>(() => NewStore(new StagedUploadOptions { MaxFileBytes = 10_000L * 128 * 1024 * 1024 + 1 }));
    }

    [UnitTest]
    public async Task StorageFailure_MessagesAndLogs_NameNoBucketKeyUploadOrCredential()
    {
        var parts = await WritePartsAsync(Filled(S3PartBytes, 1), Filled(1024, 2));
        var detail = $"Access Denied for {Bucket}/{SessionPrefix}content.x uploadId=upload-123 credential {AccessKeyId}";
        _s3.Client.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CompleteMultipartUploadResponse>(InMemoryS3.Failure("AccessDenied", HttpStatusCode.Forbidden, detail)));

        var failure = await Assert.ThrowsAsync<StagedUploadException>(() => _store.AssembleAsync(_sessionId, parts));

        var surfaced = string.Join('\n', _logger.Messages.Append(failure.ToString()));
        foreach (var secret in new[] { Bucket, KeyPrefix, "staged-uploads/", "upload-123", "uploadId", "AKIA", "amazonaws.com", "X-Amz-" })
        {
            Assert.DoesNotContain(secret, surfaced, StringComparison.Ordinal);
        }

        Assert.Contains("AccessDenied", surfaced, StringComparison.Ordinal);
    }

    private AwsS3StagedContentStore NewStore(StagedUploadOptions staged)
        => NewStore(new AwsS3Options { BucketName = Bucket, Region = "us-west-2", KeyPrefix = KeyPrefix }, staged);

    private AwsS3StagedContentStore NewStore(AwsS3Options s3, StagedUploadOptions? staged = null)
        => new(
            Options.Create(new CloudStorageOptions { Provider = CloudStorageProvider.AwsS3, AwsS3 = s3 }),
            Options.Create(staged ?? new StagedUploadOptions()),
            _logger,
            _s3.Client);

    // The real client wraps anything thrown while it copies a request body.
    private void SendBodyThroughAWrappingClient()
        => _s3.Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            try
            {
                await call.Arg<PutObjectRequest>().InputStream.CopyToAsync(Stream.Null);
            }
            catch (Exception exception)
            {
                throw new HttpRequestException("Error while copying content to a stream.", exception);
            }

            return new PutObjectResponse { ETag = "\"unused\"" };
        });

    private Task<StagedContentWrite> WritePartAsync(int number, byte[] content, long? declaredBytes = null)
        => _store.WritePartAsync(_sessionId, new StagedPartContent(number, declaredBytes ?? content.Length, new MemoryStream(content)));

    private async Task<List<StagedUploadPart>> WritePartsAsync(params byte[][] contents)
    {
        var parts = new List<StagedUploadPart>();
        for (var index = 0; index < contents.Length; index++)
        {
            var written = await WritePartAsync(index + 1, contents[index]);
            parts.Add(new StagedUploadPart { Number = index + 1, SizeBytes = written.SizeBytes, Sha256 = written.Sha256, StorageKey = written.StorageKey });
        }

        return parts;
    }

    private async Task<byte[]> ReadAsync(string storageKey)
    {
        await using var stream = await _store.OpenReadAsync(_sessionId, storageKey);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static byte[] Filled(int length, byte value) => Enumerable.Repeat(value, length).ToArray();

    private static async Task ShouldFailAsync(Func<Task> action, StagedUploadFailure failure)
        => Assert.Equal(failure, (await Assert.ThrowsAsync<StagedUploadException>(action)).Failure);

    private sealed class DisconnectingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new BadHttpRequestException("Unexpected end of request content.");
    }
}
