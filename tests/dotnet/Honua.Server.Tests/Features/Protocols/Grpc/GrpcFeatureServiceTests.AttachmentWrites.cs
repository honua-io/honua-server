// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Cryptography;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcFeatureServiceTests
{
    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_BindsPublicLayerToResolvedStorageParent()
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(call.Arg<AttachmentUploadRequest>())));
        using var context = CreateCallContext(null, null, null, services => services.AddSingleton(store));
        var response = await _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest
        {
            Upload = ValidAttachmentUpload()
        }, context);
        response.Session.MaxChunkBytes.Should().Be(1024 * 1024);
        await store.Received(1).BeginAsync(Arg.Is<AttachmentUploadRequest>(value =>
            value.ServiceId == "test" && value.PublishedLayerId == 7 && value.LayerId == 42 && value.FeatureId == 900 && value.Operation == "chunked"),
            Arg.Any<CancellationToken>());
        await _featureReader.Received(1).QueryAsync(42, Arg.Is<FeatureQuery>(value =>
            value.PublicIdAttributeName == "objectid" && !value.ReturnPublicObjectIds &&
            value.ObjectIds != null && value.ObjectIds.Value.Contains(17)), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/UploadAttachment")]
    public async Task UploadAttachment_PublishesAcceptedChunkAndReturnsNativeDescriptor()
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(call.Arg<AttachmentUploadRequest>())));
        ArrangeAcceptedAttachmentChunk(store);
        var publisher = Substitute.For<IAttachmentUploadPublisher>();
        publisher.PublishAsync(Arg.Any<AttachmentUploadSession>(), Arg.Any<CancellationToken>())
            .Returns(Attachment.CreateForUpload(23, 900, 42, "photo.txt", "text/plain", 4, "private/file") with
            {
                NativeMetadata = new AttachmentNativeMetadata(Guid.NewGuid(), ["original"], SHA256.HashData("test"u8))
            });
        var metadata = Substitute.For<IAttachmentNativeMetadataStore>();
        metadata.GetNativeMetadataAsync(Arg.Any<AttachmentNativeMetadataQuery>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, AttachmentNativeMetadata>());
        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(publisher);
            services.AddSingleton(metadata);
        });
        var response = await _sut.UploadAttachment(new Proto.UploadAttachmentRequest
        {
            Upload = ValidAttachmentUpload(),
            Content = ByteString.CopyFromUtf8("test")
        }, context);
        await store.Received(1).BeginAsync(Arg.Is<AttachmentUploadRequest>(value => value.Operation == "unary"),
            Arg.Any<CancellationToken>());
        response.Attachment.AttachmentId.Should().Be(23);
        response.Attachment.Name.Should().Be("photo.txt");
        response.Attachment.Keywords.Should().Equal("original");
        response.Attachment.Sha256.ToByteArray().Should().Equal(SHA256.HashData("test"u8));
        await metadata.DidNotReceiveWithAnyArgs().GetNativeMetadataAsync(default!);
        await publisher.Received(1).PublishAsync(Arg.Is<AttachmentUploadSession>(value => value.NextOffsetBytes == 4 && value.Request.Operation == "unary"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/CommitAttachmentUpload")]
    public async Task CommitAttachmentUpload_ChangedStorageBinding_DoesNotPublish()
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        var request = TestUploadRequest(layerId: 99);
        var session = NewAttachmentSession(request);
        store.GetAsync(Arg.Any<AttachmentUploadSessionKey>(), Arg.Any<CancellationToken>()).Returns(session);
        var publisher = Substitute.For<IAttachmentUploadPublisher>();
        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(publisher);
        });
        var action = () => _sut.CommitAttachmentUpload(new Proto.CommitAttachmentUploadRequest
        {
            SessionId = session.SessionId.ToString("D")
        }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        await publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_AllowsParentOwner()
    {
        ArrangeAttachmentEditing("test-user");
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(call.Arg<AttachmentUploadRequest>())));
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"), null, null,
            services => services.AddSingleton(store));
        var response = await _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest
        {
            Upload = ValidAttachmentUpload()
        }, context);
        response.Session.Should().NotBeNull();
        await store.Received(1).BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>());
        await AssertAttachmentOwnerQueryAsync();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_DeniesAnotherParentOwner()
    {
        ArrangeAttachmentEditing("another-user");
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"), null, null,
            services => services.AddSingleton(store));
        var action = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest
        {
            Upload = ValidAttachmentUpload()
        }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        await store.DidNotReceiveWithAnyArgs().BeginAsync(default!);
        await AssertAttachmentOwnerQueryAsync();
    }

    private async Task AssertAttachmentOwnerQueryAsync() =>
        await _featureReader.Received(1).QueryAsync(42, Arg.Is<FeatureQuery>(query =>
            query.PublicIdAttributeName == null && query.ObjectIds != null && query.ObjectIds.Value.Contains(900) &&
            query.OutFields != null && query.OutFields.Value.Contains("owner") &&
            query.EnforcedMaskedFields != null && query.EnforcedMaskedFields.Value.IsEmpty), Arg.Any<CancellationToken>());

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task DeleteAttachment_OwnerPolicyDeniesBeforeMutation()
    {
        ArrangeAttachmentEditing("another-user");
        var store = Substitute.For<IAttachmentMutationStore>();
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"), null, null,
            services => services.AddSingleton(store));
        var action = () => _sut.DeleteAttachment(new Proto.DeleteAttachmentRequest
        {
            Parent = ValidAttachmentUpload().Parent,
            AttachmentId = 23,
            IdempotencyKey = "delete"
        }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        await store.DidNotReceiveWithAnyArgs().DeleteAsync(default!);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/CommitAttachmentUpload")]
    public async Task CommitAttachmentUpload_RechecksParentOwnerBeforePublishing()
    {
        ArrangeAttachmentEditing("another-user");
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        var session = NewAttachmentSession(TestUploadRequest());
        store.GetAsync(Arg.Any<AttachmentUploadSessionKey>(), Arg.Any<CancellationToken>()).Returns(session);
        var publisher = Substitute.For<IAttachmentUploadPublisher>();
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"), null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(publisher);
        });
        var action = () => _sut.CommitAttachmentUpload(new Proto.CommitAttachmentUploadRequest
        {
            SessionId = session.SessionId.ToString("D")
        }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        await publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!);
    }

    [UnitTheory]
    [InlineData("image/png")]
    [InlineData("TEXT/PLAIN; charset=utf-8")]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_AcceptsConfiguredMimeTypes(string contentType)
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(call.Arg<AttachmentUploadRequest>())));
        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*, text/plain" }
            }));
        });
        var upload = ValidAttachmentUpload();
        upload.ContentType = contentType;
        var action = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest { Upload = upload }, context);
        var response = await action();
        response.Session.Should().NotBeNull();
        response.Session.SessionId.Should().NotBeNullOrWhiteSpace();
        response.Session.MaxChunkBytes.Should().Be(1024 * 1024);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_RejectsUnconfiguredMimeType()
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*, text/plain" }
            }));
        });
        var upload = ValidAttachmentUpload();
        upload.ContentType = "application/octet-stream";
        var action = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest { Upload = upload }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        await store.DidNotReceiveWithAnyArgs().BeginAsync(default!);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("image/svg+xml")]
    [InlineData("image/svg+xml; charset=utf-8")]
    [InlineData("text/html")]
    [InlineData("application/xhtml+xml")]
    [InlineData("text/javascript")]
    [InlineData("application/javascript")]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_BlocksActiveMimeTypesEvenUnderWildcards(string contentType)
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*, text/*, application/*" }
            }));
        });
        var upload = ValidAttachmentUpload();
        upload.ContentType = contentType;
        var action = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest { Upload = upload }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        await store.DidNotReceiveWithAnyArgs().BeginAsync(default!);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("../escape.png")]
    [InlineData("nested/photo.png")]
    [InlineData("nested\\photo.png")]
    [InlineData("bad\0name.png")]
    [InlineData("bad\r\nname.png")]
    [InlineData("payload.exe")]
    [InlineData("script.js")]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    public async Task BeginAttachmentUpload_RejectsUnsafeFilenames(string fileName)
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        using var context = CreateCallContext(null, null, null, services => services.AddSingleton(store));
        var upload = ValidAttachmentUpload();
        upload.Name = fileName;

        var action = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest { Upload = upload }, context);

        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        await store.DidNotReceiveWithAnyArgs().BeginAsync(default!);
    }

    [UnitTest]
    [SecurityTest]
    [Endpoint("POST /geospatial.v1.FeatureService/UploadAttachment")]
    public async Task UploadAttachment_RejectsForgedPngMagicBytesBeforeSessionCreation()
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        var svgBytes = System.Text.Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        var upload = ValidAttachmentUpload();
        upload.Name = "disguised.png";
        upload.ContentType = "image/png";
        upload.SizeBytes = svgBytes.Length;
        upload.Sha256 = ByteString.CopyFrom(SHA256.HashData(svgBytes));

        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*" }
            }));
        });

        var action = () => _sut.UploadAttachment(new Proto.UploadAttachmentRequest
        {
            Upload = upload,
            Content = ByteString.CopyFrom(svgBytes),
        }, context);

        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        await store.DidNotReceiveWithAnyArgs().BeginAsync(default!);
    }

    [UnitTest]
    [SecurityTest]
    [Endpoint("POST /geospatial.v1.FeatureService/UploadAttachment")]
    public async Task UploadAttachment_AcceptsValidPngMagicBytes()
    {
        ArrangeAttachmentEditing();
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        var upload = BuildValidPngUpload(pngBytes);
        var (store, publisher, metadata) = CreateValidPngAttachmentMocks(pngBytes.Length);

        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(publisher);
            services.AddSingleton(metadata);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*" }
            }));
        });

        var response = await _sut.UploadAttachment(new Proto.UploadAttachmentRequest
        {
            Upload = upload,
            Content = ByteString.CopyFrom(pngBytes),
        }, context);

        response.Attachment.AttachmentId.Should().Be(24);
        await store.Received(1).BeginAsync(Arg.Is<AttachmentUploadRequest>(r => r.Filename == "photo.png"), Arg.Any<CancellationToken>());
    }

    private static Proto.AttachmentUploadMetadata BuildValidPngUpload(byte[] pngBytes)
    {
        var upload = ValidAttachmentUpload();
        upload.Name = "photo.png";
        upload.ContentType = "image/png";
        upload.SizeBytes = pngBytes.Length;
        upload.Sha256 = ByteString.CopyFrom(SHA256.HashData(pngBytes));
        return upload;
    }

    private static (
        IAttachmentUploadSessionStore Store,
        IAttachmentUploadPublisher Publisher,
        IAttachmentNativeMetadataStore Metadata) CreateValidPngAttachmentMocks(int length)
    {
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(call.Arg<AttachmentUploadRequest>())));
        store.AppendAsync(Arg.Any<AttachmentUploadChunk>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(
                TestUploadRequest(call.Arg<AttachmentUploadChunk>().Key.OwnerId, "unary")) with
            { NextOffsetBytes = length }));
        var publisher = Substitute.For<IAttachmentUploadPublisher>();
        publisher.PublishAsync(Arg.Any<AttachmentUploadSession>(), Arg.Any<CancellationToken>())
            .Returns(Attachment.CreateForUpload(24, 900, 42, "photo.png", "image/png", length, "private/file"));
        var metadata = Substitute.For<IAttachmentNativeMetadataStore>();
        metadata.GetNativeMetadataAsync(Arg.Any<AttachmentNativeMetadataQuery>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, AttachmentNativeMetadata>());
        return (store, publisher, metadata);
    }

    [UnitTest]
    [SecurityTest]
    [Endpoint("POST /geospatial.v1.FeatureService/UploadAttachmentChunk")]
    public async Task UploadAttachmentChunk_OffsetZero_RejectsForgedMagicBytesBeforeAppending()
    {
        ArrangeAttachmentEditing();
        var forgedBytes = System.Text.Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");
        var request = TestUploadRequest() with
        {
            Filename = "photo.png",
            ContentType = "image/png",
            ExpectedSize = forgedBytes.Length,
            Sha256 = SHA256.HashData(forgedBytes),
        };
        var session = NewAttachmentSession(request);
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.GetAsync(Arg.Any<AttachmentUploadSessionKey>(), Arg.Any<CancellationToken>()).Returns(session);

        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*" }
            }));
        });

        var action = () => _sut.UploadAttachmentChunk(new Proto.UploadAttachmentChunkRequest
        {
            SessionId = session.SessionId.ToString("D"),
            OffsetBytes = 0,
            Content = ByteString.CopyFrom(forgedBytes),
            Sha256 = ByteString.CopyFrom(SHA256.HashData(forgedBytes)),
        }, context);

        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        await store.DidNotReceiveWithAnyArgs().AppendAsync(default!);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/CommitAttachmentUpload")]
    public async Task CommitAttachmentUpload_ChangedMimePolicy_DoesNotPublish()
    {
        ArrangeAttachmentEditing();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        var session = NewAttachmentSession(TestUploadRequest());
        store.GetAsync(Arg.Any<AttachmentUploadSessionKey>(), Arg.Any<CancellationToken>()).Returns(session);
        var publisher = Substitute.For<IAttachmentUploadPublisher>();
        using var context = CreateCallContext(null, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(publisher);
            services.AddSingleton(Options.Create(new LimitsOptions
            {
                Attachments = new AttachmentLimits { AllowedMimeTypes = "image/*" }
            }));
        });
        var action = () => _sut.CommitAttachmentUpload(new Proto.CommitAttachmentUploadRequest
        {
            SessionId = session.SessionId.ToString("D")
        }, context);
        (await action.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        await publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!);
        await _sut.AbortAttachmentUpload(new Proto.AbortAttachmentUploadRequest
        {
            SessionId = session.SessionId.ToString("D")
        }, context);
        await store.Received(1).AbortAsync(Arg.Any<AttachmentUploadSessionKey>(), Arg.Any<CancellationToken>());
    }

    private static void ArrangeAcceptedAttachmentChunk(IAttachmentUploadSessionStore store)
    {
        store.AppendAsync(Arg.Any<AttachmentUploadChunk>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(
                TestUploadRequest(call.Arg<AttachmentUploadChunk>().Key.OwnerId, "unary")) with
            { NextOffsetBytes = 4 }));
    }

    private void ArrangeAttachmentEditing(string? owner = null)
    {
        var resource = _testResource with
        {
            Editing = new MetadataV2ObjectEditing { SupportsAttachments = true },
            OwnerEditPolicy = owner is null ? null : new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "owner" },
            SchemaFields = owner is null ? _testResource.SchemaFields :
                [.. _testResource.SchemaFields, new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String }]
        };
        var triple = CreateTriple(_testService, resource);
        triple = triple with
        {
            StorageLayerId = 42,
            Publication = triple.Publication with { Identifier = new MetadataV2LayerIdentifier { Value = "7", IsNumeric = true } }
        };
        _resourceValidator.ValidateServiceLayerV2Async("test", 7, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple));
        _featureReader.QueryAsync(42, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(900, null, ImmutableDictionary<string, object?>.Empty.Add("owner", owner))]));
    }

    private static Proto.AttachmentUpload ValidAttachmentUpload() => new()
    {
        Parent = new Proto.AttachmentParent { ServiceId = "test", LayerId = 7, ObjectId = 17 },
        Name = "photo.txt",
        ContentType = "text/plain",
        IdempotencyKey = "test-upload",
        SizeBytes = 4,
        Sha256 = ByteString.CopyFrom(SHA256.HashData("test"u8))
    };

    private static AttachmentUploadRequest TestUploadRequest(
        string ownerId = "owner", string operation = "chunked", int layerId = 42) => new()
        {
            OwnerId = ownerId,
            ServiceId = "test",
            LayerId = layerId,
            PublishedLayerId = 7,
            FeatureId = 900,
            Operation = operation,
            IdempotencyKey = "test-upload",
            Filename = "photo.txt",
            ContentType = "text/plain",
            ExpectedSize = 4,
            Sha256 = SHA256.HashData("test"u8),
            MaxChunkBytes = 1024 * 1024,
            Lifetime = TimeSpan.FromHours(24)
        };

    private static AttachmentUploadSession NewAttachmentSession(AttachmentUploadRequest request) => new()
    {
        SessionId = Guid.NewGuid(),
        Request = request,
        NextOffsetBytes = 0,
        State = AttachmentUploadState.Uploading,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
    };

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/UploadAttachment")]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    [Endpoint("POST /geospatial.v1.FeatureService/ListAttachments")]
    [Endpoint("POST /geospatial.v1.FeatureService/GetAttachmentUrl")]
    public async Task WriteOnlyCaller_CanUploadAndDeleteAttachment_WhileReadsDeny()
    {
        ArrangeWriteOnlyAttachmentLayer();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        store.BeginAsync(Arg.Any<AttachmentUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(NewAttachmentSession(call.Arg<AttachmentUploadRequest>())));
        var mutations = Substitute.For<IAttachmentMutationStore>();
        var writer = CreateAuthenticatedUser("data-editor");
        using var context = CreateCallContext(writer, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(mutations);
        });

        var begin = await _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest
        {
            Upload = ValidAttachmentUpload()
        }, context);
        begin.Session.SessionId.Should().NotBeNullOrEmpty();

        var deleted = await _sut.DeleteAttachment(new Proto.DeleteAttachmentRequest
        {
            Parent = new Proto.AttachmentParent { ServiceId = "test", LayerId = 7, ObjectId = 17 },
            AttachmentId = 5,
            IdempotencyKey = "delete-key"
        }, context);
        deleted.AttachmentId.Should().Be(5);

        await AssertAttachmentReadsDeniedAsync(context);
    }

    private async Task AssertAttachmentReadsDeniedAsync(ServerCallContext context)
    {
        var list = () => _sut.ListAttachments(new Proto.ListAttachmentsRequest
        {
            Parent = new Proto.AttachmentParent { ServiceId = "test", LayerId = 7, ObjectId = 17 }
        }, context);
        (await list.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        var url = () => _sut.GetAttachmentUrl(new Proto.GetAttachmentUrlRequest
        {
            Parent = new Proto.AttachmentParent { ServiceId = "test", LayerId = 7, ObjectId = 17 },
            AttachmentId = 5
        }, context);
        (await url.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/BeginAttachmentUpload")]
    [Endpoint("POST /geospatial.v1.FeatureService/DeleteAttachment")]
    public async Task WriteOnlyCaller_HiddenParent_ReturnsNotFound_AndNoAccessDeniesBeforeRead()
    {
        ArrangeWriteOnlyAttachmentLayerWithHiddenParent();
        var store = Substitute.For<IAttachmentUploadSessionStore>();
        var mutations = Substitute.For<IAttachmentMutationStore>();
        var writer = CreateAuthenticatedUser("data-editor");
        using var writerCtx = CreateCallContext(writer, null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(mutations);
        });

        var begin = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest
        {
            Upload = ValidAttachmentUpload()
        }, writerCtx);
        (await begin.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);

        var delete = () => _sut.DeleteAttachment(new Proto.DeleteAttachmentRequest
        {
            Parent = new Proto.AttachmentParent { ServiceId = "test", LayerId = 7, ObjectId = 17 },
            AttachmentId = 5,
            IdempotencyKey = "delete-hidden"
        }, writerCtx);
        (await delete.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);

        _featureReader.ClearReceivedCalls();
        using var deniedCtx = CreateCallContext(CreateAuthenticatedUser("outsider"), null, null, services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(mutations);
        });
        var denied = () => _sut.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest
        {
            Upload = ValidAttachmentUpload()
        }, deniedCtx);
        (await denied.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        await _featureReader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    private void ArrangeWriteOnlyAttachmentLayer()
        => ConfigureWriteOnlyAttachmentLayer(
            QueryResult<Feature>.Create(1, [Feature.Create(900, null, ImmutableDictionary<string, object?>.Empty)]));

    private void ArrangeWriteOnlyAttachmentLayerWithHiddenParent()
        => ConfigureWriteOnlyAttachmentLayer(QueryResult<Feature>.Create(0, []));

    private void ConfigureWriteOnlyAttachmentLayer(QueryResult<Feature> parentQueryResult)
    {
        var policy = new AccessPolicy { AllowedRoles = ["reader"], AllowedWriteRoles = ["data-editor"] };
        var service = _testService with { AccessPolicy = policy };
        var resource = _testResource with
        {
            AccessPolicy = policy,
            Editing = new MetadataV2ObjectEditing { SupportsAttachments = true }
        };
        var triple = CreateTriple(service, resource);
        triple = triple with
        {
            StorageLayerId = 42,
            Publication = triple.Publication with { Identifier = new MetadataV2LayerIdentifier { Value = "7", IsNumeric = true } }
        };
        _resourceValidator.ValidateServiceLayerV2Async("test", 7, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple));
        _featureReader.QueryAsync(42, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(parentQueryResult);
    }
}
