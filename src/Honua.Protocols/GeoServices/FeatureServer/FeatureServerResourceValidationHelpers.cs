// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static class FeatureServerResourceValidationHelpers
{
    private const string FeatureServerProtocol = "FeatureServer";

    internal readonly record struct ServiceValidationV2Result(
        bool IsValid,
        MetadataV2Service? Service,
        IResult? ErrorResult);

    public static async Task<ServiceValidationV2Result> ValidateServiceV2Async(
        IResourceValidator resourceValidator,
        string serviceId,
        HttpContext context,
        ILogger? logger,
        CancellationToken cancellationToken = default)
    {
        var result = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            FeatureServerProtocol,
            context,
            logger != null ? id => FeatureServerLog.ServiceNotFound(logger, id) : null,
            requireServiceAccess: false,
            cancellationToken).ConfigureAwait(false);

        return new ServiceValidationV2Result(result.IsValid, result.Service, result.ErrorResult);
    }

    public static Task<ServiceResourceValidationHelpers.ServiceLayerValidationV2Result> ValidateServiceLayerV2Async(
        IResourceValidator resourceValidator,
        string serviceId,
        int layerId,
        HttpContext context,
        ILogger? logger,
        CancellationToken cancellationToken = default)
        => ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger,
            FeatureServerProtocol,
            cancellationToken);

    public static Task<ServiceResourceValidationHelpers.ServiceLayerValidationV2Result> ValidateServiceLayerV2Async(
        IResourceValidator resourceValidator,
        string serviceId,
        int layerId,
        HttpContext context,
        ILogger? logger,
        string requiredProtocol,
        CancellationToken cancellationToken = default)
        => ServiceResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            requiredProtocol,
            context,
            logger != null ? id => FeatureServerLog.ServiceNotFound(logger, id) : null,
            logger != null ? (id, layer) => FeatureServerLog.LayerNotFound(logger, id, layer) : null,
            cancellationToken);
}
