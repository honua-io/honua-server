// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Grpc.Core;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed partial class HonuaFeatureService
{
    private static readonly IDatumTransformationCatalog DefaultDatumCatalog =
        GeoServicesDatumTransformationCatalog.Create();

    private static DatumTransformationSelection? ResolveOutputDatumTransformation(
        Proto.QueryFeaturesRequest request,
        (SpatialReference LayerSpatialReference, int? OutputSrid) crs,
        IServiceProvider requestServices)
    {
        var wkid = request.DatumTransformationWkid;
        if (wkid == 0)
        {
            return null;
        }

        if (wkid < 0)
        {
            throw InvalidDatumArgument("datum_transformation_wkid must be a positive WKID.");
        }

        var (layerSpatialReference, outputSrid) = crs;
        if (!outputSrid.HasValue)
        {
            throw InvalidDatumArgument("datum_transformation_wkid requires out_sr.");
        }

        var fromSrid = layerSpatialReference.ToSrid();
        if (fromSrid <= 0 || fromSrid == outputSrid.Value)
        {
            throw InvalidDatumArgument(string.Create(
                CultureInfo.InvariantCulture,
                $"datum_transformation_wkid {wkid} does not apply without reprojection."));
        }

        var catalog = requestServices.GetService<IDatumTransformationCatalog>() ?? DefaultDatumCatalog;
        if (!catalog.TryGetByWkid(wkid, fromSrid, outputSrid.Value, out var selection))
        {
            throw InvalidDatumArgument(string.Create(
                CultureInfo.InvariantCulture,
                $"datum_transformation_wkid {wkid} is not supported for {fromSrid} -> {outputSrid.Value}."));
        }

        return selection;
    }

    private static RpcException InvalidDatumArgument(string message)
        => new(new Status(StatusCode.InvalidArgument, message));
}
