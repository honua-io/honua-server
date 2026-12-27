// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

[Collection("Unit")]
public sealed class PublicExportSqlQueryEligibilityTests
{
    [UnitTest]
    public void ExportLayerSource_ParameterizedSqlQuery_IsUnsupportedForStaticExports()
    {
        var (resource, binding, _) = CreateFixture(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT objectid, name FROM parcels WHERE pop >= %min_pop%",
            Parameters =
            [
                new SqlQueryParameterDefinition
                {
                    Name = "min_pop",
                    DataType = SqlQueryParameterType.Int,
                    DefaultValue = "0"
                }
            ]
        });

        ExportLayerSource.ResolveBindingMode(resource, binding)
            .Should()
            .Be(ExportLayerSource.ExportBindingMode.Unsupported);
        ExportLayerSource.IsSupportedBinding(resource, binding).Should().BeFalse();
    }

    [UnitTest]
    public void ExportLayerSource_ZeroParameterSqlQuery_ResolvesAsSourceBacked()
    {
        var (resource, binding, _) = CreateFixture(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT objectid, name FROM parcels"
        });

        ExportLayerSource.ResolveBindingMode(resource, binding)
            .Should()
            .Be(ExportLayerSource.ExportBindingMode.SourceBacked);
        ExportLayerSource.IsSupportedBinding(resource, binding).Should().BeTrue();
    }

    [UnitTest]
    public void PublicExportPromoter_ParameterizedSqlQuery_IsFlaggedIneligible()
    {
        var (_, _, parameterizedSnapshot) = CreateFixture(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT objectid, name FROM parcels WHERE pop >= %min_pop%",
            Parameters =
            [
                new SqlQueryParameterDefinition
                {
                    Name = "min_pop",
                    DataType = SqlQueryParameterType.Int,
                    DefaultValue = "0"
                }
            ]
        });
        var (_, _, staticSnapshot) = CreateFixture(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT objectid, name FROM parcels"
        });
        var target = new PublicExportLayerTarget("svc-1", "res-1", "pub-1");

        ExportLayerSource.IsParameterizedSqlQuery(parameterizedSnapshot, target).Should().BeTrue();
        ExportLayerSource.IsParameterizedSqlQuery(staticSnapshot, target).Should().BeFalse();
    }

    private static (MetadataV2Object Resource, MetadataV2StorageBinding Binding, MetadataV2GraphSnapshot Snapshot)
        CreateFixture(MetadataV2SqlQueryBinding sqlQuery)
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "public" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true }
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
            ]
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-1", Name = "binding-1" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = 1,
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = sqlQuery,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = 0,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };

        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Services = [service],
                Resources = [resource],
                StorageBindings = [binding],
                Publications = [publication]
            },
            "\"etag-sqlq\"",
            DateTimeOffset.UtcNow);
        return (resource, binding, snapshot);
    }
}
