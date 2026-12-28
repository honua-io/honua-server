// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.ObjectStorage;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Core.Tests;

public sealed partial class CoreHardeningWave4BatchATests
{
    [UnitTest]
    public void LayerPublishSourceMetadataBounds_RejectsUnorderedRangeAndOversizedCounts()
    {
        var unorderedRange = new Dictionary<string, MetadataV2FieldDomain>
        {
            ["d"] = new() { Type = "range", Range = [JsonSerializer.SerializeToElement(10), JsonSerializer.SerializeToElement(5)] }
        };
        var unorderedTextRange = new Dictionary<string, MetadataV2FieldDomain>
        {
            ["d"] = new() { Type = "range", Range = [JsonSerializer.SerializeToElement("10"), JsonSerializer.SerializeToElement("5")] }
        };
        var nonFiniteRange = new Dictionary<string, MetadataV2FieldDomain>
        {
            ["d"] = new() { Type = "range", Range = [JsonSerializer.SerializeToElement("NaN"), JsonSerializer.SerializeToElement("5")] }
        };
        var validTextRange = new Dictionary<string, MetadataV2FieldDomain>
        {
            ["d"] = new() { Type = "range", Range = [JsonSerializer.SerializeToElement("0"), JsonSerializer.SerializeToElement("100000")] }
        };
        var validOpenEndedRange = new Dictionary<string, MetadataV2FieldDomain>
        {
            ["d"] = new() { Type = "range", Range = [JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement<object?>(null)] }
        };
        var tooManyDomains = Enumerable.Range(0, LayerPublishSourceMetadataBounds.MaxFieldDomains + 1)
            .ToDictionary(static i => $"f{i}", static _ => new MetadataV2FieldDomain { Type = "range" });

        LayerPublishSourceMetadataBounds.TryValidate(unorderedRange, null, null, out _).Should().BeFalse();
        LayerPublishSourceMetadataBounds.TryValidate(unorderedTextRange, null, null, out _).Should().BeFalse();
        LayerPublishSourceMetadataBounds.TryValidate(nonFiniteRange, null, null, out _).Should().BeFalse();
        LayerPublishSourceMetadataBounds.TryValidate(tooManyDomains, null, null, out _).Should().BeFalse();
        LayerPublishSourceMetadataBounds.TryValidate(validTextRange, null, null, out _).Should().BeTrue();
        LayerPublishSourceMetadataBounds.TryValidate(validOpenEndedRange, null, null, out _).Should().BeTrue();
    }

    [UnitTest]
    public void AdaptiveSampler_ZeroThresholds_NeverPoisonsRateWithNaN()
    {
        var options = Options.Create(new AdaptiveSamplingOptions
        {
            Enabled = false,
            BaseSamplingRate = 0.5,
            Error = new ErrorSamplingOptions { ErrorRateThreshold = 0 },
            Load = new LoadSamplingOptions
            {
                CpuThreshold = 0,
                MemoryThreshold = 0,
                ActiveRequestThreshold = 0,
                ResponseTimeThresholdMs = 0,
            },
        });
        var collector = Substitute.For<ISystemMetricsCollector>();
        collector.GetCurrentMetrics().Returns(new SystemMetrics());
        using var sampler = new AdaptiveSampler(options, collector, NullLogger<AdaptiveSampler>.Instance);

        double.IsFinite(sampler.GetCurrentSamplingRate()).Should().BeTrue();
    }

    [UnitTest]
    public void WorkflowDefinitionValidator_NullLists_ReturnsValidationFailuresWithoutThrowing()
    {
        var step = new WorkflowStepDefinition
        {
            StepId = "s1",
            Plan = new AnalysisPlan
            {
                PlanId = "p1",
                IntentId = "i1",
                Steps = [new AnalysisPlanStep { StepId = "a1", Kind = AnalysisPlanStepKind.QueryFeatures }],
            },
            DependsOn = null!,
            InputBindings = null!,
        };
        var definition = new WorkflowDefinition
        {
            WorkflowId = "w1",
            Name = "Workflow",
            Steps = [step],
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };

        WorkflowDefinitionValidator.Validate(definition).Should().BeEmpty();
        step.DependsOn.Should().BeEmpty();
        step.InputBindings.Should().BeEmpty();
    }

    [UnitTest]
    public void WorkflowPackageGraphValidator_NullNodesAndEdges_ReturnsStructuredFailures()
    {
        var graph = new WorkflowGraph
        {
            Nodes = [null!],
            Edges = [null!, new WorkflowEdge { SourceNodeId = null!, TargetNodeId = null! }],
        };

        var result = WorkflowPackageGraphValidator.Validate(graph, new Dictionary<string, WorkflowNodeDefinition>());

        result.IsValid.Should().BeFalse();
        result.Failures.Select(static f => f.Code).Should().Contain(["NULL_NODE", "NULL_EDGE"]);
    }

    [UnitTest]
    public async Task FormPackageValidator_OverflowAttachmentSizes_ReportsTotalExceededWithoutThrowing()
    {
        var validator = CreateAttachmentValidator();
        var version = new FormPackageVersion
        {
            Status = FormPackageStatus.Published,
            Package = CreateAttachmentPackage(),
        };
        var request = new FormSubmissionRequest
        {
            Operation = FormSubmissionOperations.Create,
            Attachments =
            [
                new FormSubmissionAttachmentDescriptor { FieldId = "photo", PartName = "a", SizeBytes = long.MaxValue },
                new FormSubmissionAttachmentDescriptor { FieldId = "photo", PartName = "b", SizeBytes = long.MaxValue },
            ],
        };

        var result = await validator.ValidateSubmissionAsync(version, request);

        result.Issues.Select(static i => i.Code).Should().Contain("attachmentTotalSizeExceeded");
    }

    private static FormPackageValidator CreateAttachmentValidator()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r", Name = "R" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Editing = new MetadataV2ObjectEditing { SupportsAttachments = true },
            SchemaFields = [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer }],
        };
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "test", Name = "test" } };
        var layer = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "layer-0", Name = "0" }, ServiceId = "test", ObjectId = "r", LayerIndex = 0 };
        var resolver = Substitute.For<IFormTargetMetadataResolver>();
        resolver.ResolveAsync(Arg.Any<FormTargetDefinition?>(), Arg.Any<CancellationToken>())
            .Returns(new FormTargetMetadataResolution(service, layer, resource, 0));
        return new FormPackageValidator(resolver, Options.Create(new LimitsOptions()));
    }

    [UnitTest]
    public void RasterOutputJson_UnicodeEscapedDiscriminator_IsDetected()
    {
        const string escaped = "{\"\\u006futputType\":\"inline\"}";
        RasterOutputJson.LooksLikeDescriptor(escaped).Should().BeTrue();
    }

    [UnitTest]
    public void RasterOutputJson_Deserialize_RejectsUnsupportedContractVersion()
    {
        var payload = new byte[] { 1, 2, 3 };
        var descriptor = new InlineRasterOutputDescriptor
        {
            JobId = "job-1",
            AttemptNumber = 1,
            OutputName = "out",
            OutputContractVersion = RasterOutputContract.CurrentVersion + 10,
            Content = new RasterContentIdentity
            {
                SizeBytes = payload.Length,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", Convert.ToHexStringLower(SHA256.HashData(payload))),
            },
            ProducingEngine = RasterOutputContract.GdalWorkerEngine,
            Payload = payload,
        };
        var json = RasterOutputJson.Serialize(descriptor);

        var act = () => RasterOutputJson.Deserialize(json);

        act.Should().Throw<JsonException>();
    }

    private static FormPackageDocument CreateAttachmentPackage() => new()
    {
        Title = "Upload Form",
        Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
        Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["photo"] }],
        Fields = [new FormFieldDefinition { FieldId = "photo", Label = "Photo", Type = "attachment", SectionId = "main" }],
        SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create], AllowAttachments = true },
        AttachmentPolicy = new FormAttachmentPolicy
        {
            Enabled = true,
            MaxAttachmentsPerSubmission = 5,
            MaxAttachmentBytes = 1000,
            MaxTotalBytes = 1500,
        },
    };

    private static AuditEvent SampleAuditEvent(string action) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        EventType = AuditEventType.AdminAction,
        Actor = "actor",
        ActorType = AuditActorType.UserId,
        ResourceType = "layer",
        Action = action,
        Outcome = AuditOutcome.Denied,
        CorrelationId = "corr",
    };

    private static IFeatureReader OwnerReader(long featureId, string owner)
    {
        var reader = Substitute.For<IFeatureReader>();
        var feature = Feature.Create(featureId, null, ImmutableDictionary<string, object?>.Empty.Add("owner", owner));
        reader.QueryAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, [feature])));
        return reader;
    }

    private static OperationDescriptor BuildDescriptor(string operationId) => new()
    {
        OperationId = operationId,
        ProviderId = "test",
        Title = operationId,
        Description = operationId,
        Category = "Admin",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.CreatesMetadata,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = false,
        },
    };

    private static byte[] PointZWkb(double z)
    {
        var wkb = new byte[5 + (3 * sizeof(double))];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 1001);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13), 2);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(21), z);
        return wkb;
    }

    private static byte[] CollectionZWithFlatPointWkb()
    {
        var point = new byte[5 + (2 * sizeof(double))];
        point[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(point.AsSpan(1), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(point.AsSpan(5), 1);
        BinaryPrimitives.WriteDoubleLittleEndian(point.AsSpan(13), 2);

        var collection = new byte[9 + point.Length];
        collection[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(1), 1007);
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(5), 1);
        point.CopyTo(collection.AsSpan(9));
        return collection;
    }
}
