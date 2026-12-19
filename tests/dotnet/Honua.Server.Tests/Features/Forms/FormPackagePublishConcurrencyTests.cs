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
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Forms;

[Trait("Tier", "Fast")]
public sealed class FormPackagePublishConcurrencyTests
{
    [Fact]
    public async Task PublishAsync_DraftMutatedAfterValidation_ReturnsConflictWithoutSuccessAudit()
    {
        string? receivedETag = null;
        var store = CreateRacingStore(etag => receivedETag = etag);
        var auditEvents = new List<AuditEvent>();
        var audit = Substitute.For<IAuditLog>();
        audit.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                auditEvents.Add(call.ArgAt<AuditEvent>(0));
                return "1";
            });
        var service = new FormPackageLifecycleService(
            store, CreateValidator(), audit, NullLogger<FormPackageLifecycleService>.Instance);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "editor")], "test")),
        };
        httpContext.Response.Body = new MemoryStream();

        var result = await service.PublishAsync(httpContext, "inspection", 1);
        var statusCodeResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);

        Assert.Equal(StatusCodes.Status409Conflict, statusCodeResult.StatusCode);
        Assert.Equal("etag-validated", receivedETag);
        Assert.DoesNotContain(auditEvents, e => e.Action == "forms.package.publish" && e.Outcome == AuditOutcome.Success);
    }

    private static IFormPackageStore CreateRacingStore(Action<string> onPublish)
    {
        var store = Substitute.For<IFormPackageStore>();
        store.GetVersionAsync("inspection", 1, Arg.Any<CancellationToken>())
            .Returns(new FormPackageVersion
            {
                FormId = "inspection",
                Version = 1,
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
        store.PublishAsync(Arg.Any<FormPackagePublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onPublish(call.ArgAt<FormPackagePublishRequest>(0).ExpectedETag);
                return (FormPackageVersion?)null;
            });
        return store;
    }

    private static FormPackageValidator CreateValidator()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-test", Name = "test", Title = "Test service" },
            Options = new Dictionary<string, JsonElement> { ["capabilities"] = JsonSerializer.SerializeToElement(new[] { "Query", "Create" }) },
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
        var resolver = Substitute.For<IFormTargetMetadataResolver>();
        resolver.ResolveAsync(Arg.Any<FormTargetDefinition?>(), Arg.Any<CancellationToken>())
            .Returns(new FormTargetMetadataResolution(service, publication, resource, 0));
        return new FormPackageValidator(resolver, Options.Create(new LimitsOptions()));
    }
}
