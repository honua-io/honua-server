// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Forms;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Server.Tests.Features.Forms;

[Trait("Tier", "Fast")]
public sealed class FormPackagePublishConcurrencyTests
{
    [Fact]
    public async Task PublishAsync_DraftMutatedAfterValidation_ReturnsConflictWithoutSuccessAudit()
    {
        var store = new RacingFormPackageStore();
        var validator = CreateValidator();
        var audit = new RecordingAuditLog();
        var service = new FormPackageLifecycleService(
            store,
            validator,
            audit,
            NullLogger<FormPackageLifecycleService>.Instance);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "editor")], "test")),
        };
        httpContext.Response.Body = new MemoryStream();

        var result = await service.PublishAsync(httpContext, "inspection", 1);
        var statusCodeResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);

        Assert.Equal(StatusCodes.Status409Conflict, statusCodeResult.StatusCode);
        Assert.Equal("etag-validated", store.ReceivedExpectedETag);
        Assert.DoesNotContain(audit.Events, e => e.Action == "forms.package.publish" && e.Outcome == AuditOutcome.Success);
    }

    private static FormPackageValidator CreateValidator()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-test", Name = "test", Title = "Test service" },
            Options = new Dictionary<string, JsonElement>
            {
                ["capabilities"] = JsonSerializer.SerializeToElement(new[] { "Query", "Create" }),
            },
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "publication-inspections", Name = "0" },
            ServiceId = service.Metadata.Id,
            ResourceId = "resource-inspections",
            LayerIndex = 0,
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource-inspections", Name = "Inspections", Title = "Inspections" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                PrimaryGeometryField = "shape",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255, Nullable = true },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true },
            ],
        };
        return new FormPackageValidator(
            new StaticTargetMetadataResolver(new FormTargetMetadataResolution(service, publication, resource, 0)),
            Options.Create(new LimitsOptions()));
    }

    private sealed class StaticTargetMetadataResolver(FormTargetMetadataResolution resolution) : IFormTargetMetadataResolver
    {
        public Task<FormTargetMetadataResolution> ResolveAsync(FormTargetDefinition? target, CancellationToken cancellationToken = default)
            => Task.FromResult(resolution);
    }

    private sealed class RecordingAuditLog : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(auditEvent);
            return Task.FromResult<string?>("1");
        }
    }

    private sealed class RacingFormPackageStore : IFormPackageStore
    {
        public string? ReceivedExpectedETag { get; private set; }

        public Task<FormPackageVersion?> GetVersionAsync(string formId, int version, CancellationToken cancellationToken = default)
            => Task.FromResult<FormPackageVersion?>(new FormPackageVersion
            {
                FormId = formId,
                Version = version,
                Status = FormPackageStatus.Draft,
                ETag = "etag-validated",
                ContentHash = "hash-validated",
                Package = new FormPackageDocument
                {
                    SchemaVersion = "honua.form-package.v1",
                    Title = "Inspection",
                    Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
                    Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name"] }],
                    Fields = [new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" }],
                    SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create] },
                },
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "editor",
            });

        public Task<FormPackageVersion?> PublishAsync(FormPackagePublishRequest request, CancellationToken cancellationToken = default)
        {
            ReceivedExpectedETag = request.ExpectedETag;
            return Task.FromResult<FormPackageVersion?>(null);
        }

        public Task<FormPackageVersion?> PublishAsync(string formId, int version, FormPackageValidationResult validation, string actor, CancellationToken cancellationToken = default)
            => Task.FromResult<FormPackageVersion?>(null);

        public Task<FormPackageSummary[]> ListPackagesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormPackageVersion?> GetCurrentVersionAsync(string formId, string status, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormPackageVersion[]> ListVersionsAsync(string formId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormPackageVersion> SaveDraftAsync(FormPackageDocument package, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormPackageVersion?> UpdateDraftAsync(string formId, int version, FormPackageDocument package, string expectedETag, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormPackageVersion?> StoreValidationAsync(string formId, int version, FormPackageValidationResult validation, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormPackageVersion?> ReopenAsync(string formId, int publishedVersion, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FormSubmissionRecord?> GetSubmissionByIdempotencyAsync(string formId, int formVersion, string actorHash, string idempotencyKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CreateSubmissionAsync(Guid submissionId, string? idempotencyKey, string actorHash, string requestHash, FormPackageVersion packageVersion, FormSubmissionRequest request, string status, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CompleteSubmissionAsync(Guid submissionId, FormSubmissionResponse response, string status, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RecordAttachmentOutcomeAsync(Guid submissionId, FormSubmissionAttachmentDescriptor descriptor, FormSubmissionAttachmentOutcome outcome, FormPackageVersion packageVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteSubmissionAsync(Guid submissionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
