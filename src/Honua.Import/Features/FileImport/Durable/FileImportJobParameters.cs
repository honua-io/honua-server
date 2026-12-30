// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.Domain;

namespace Honua.Import.FileImport.Durable;

internal static class FileImportJobParameters
{
    public const string CloudFileId = "import.cloud_file_id";
    public const string FileName = "import.file_name";
    public const string FileSizeBytes = "import.file_size_bytes";
    public const string TableName = "import.table_name";
    public const string TargetSchema = "import.target_schema";
    public const string SourceSrid = "import.source_srid";
    public const string DatumTransformationName = "import.datum_transformation_name";
    public const string SourceLayer = "import.source_layer";
    public const string CsvEncoding = "import.csv_encoding";
    public const string CsvLongitudeColumn = "import.csv_longitude_column";
    public const string CsvLatitudeColumn = "import.csv_latitude_column";
    public const string DatumTransformationWkid = "import.datum_transformation_wkid";
    public const string CoordinateEpoch = "import.coordinate_epoch";
    public const string TargetSrid = "import.target_srid";
    public const string LoadMode = "import.load_mode";
    public const string KeyColumns = "import.key_columns";
    public const string SourceKind = "import.source_kind";
    public const string SourceUrl = "import.source_url";
    public const string UploadId = "import.upload_id";
    public const string AppendOnceId = "import.append_once_id";
    public const string OperationInstanceId = "import.operation_instance_id";
    public const string CorrelationId = "import.correlation_id";
    public const string AuditId = "import.audit_id";
    public const string ProposalId = "import.proposal_id";
    public const string RequestedBy = "import.requested_by";
    public const string RequestedByType = "import.requested_by_type";
    public const string RequestedByName = "import.requested_by_name";
    public const string RequestedBySubject = "import.requested_by_subject";
    public const string TenantId = "import.tenant_id";

    public const string ObjectStoreUri = "import.object_store_uri";

    public const string ObjectStoreETag = "import.object_store_etag";

    public const string ObjectStoreConnectionId = "import.object_store_connection_id";

    public const string ObjectStoreContentType = "import.object_store_content_type";

    public const string Runner = "import.runner";

    private const string EarlierOverwriteExisting = "import.overwrite_existing";

    public static Dictionary<string, string> Build(ImportRequest request, long fileSizeBytes)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.UsesCloudStorage && !request.UsesObjectStore)
        {
            throw new InvalidOperationException(
                "A durable file-import job requires the source to be staged in shared file storage (CloudFileId).");
        }

        if (request.UsesObjectStore && string.IsNullOrWhiteSpace(request.ObjectStoreETag))
        {
            throw new InvalidOperationException("An object-store import job requires the preflight ETag.");
        }

        if (request.CsvOptions is { } csv
            && csv != new CsvImportOptions { Encoding = csv.Encoding, LongitudeColumn = csv.LongitudeColumn, LatitudeColumn = csv.LatitudeColumn })
        {
            throw new NotSupportedException("CSV import options other than the encoding and coordinate columns are not carried by durable file-import jobs.");
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FileName] = request.FileName,
            [FileSizeBytes] = fileSizeBytes.ToString(CultureInfo.InvariantCulture),
            [TableName] = request.TableName,
            [LoadMode] = request.LoadMode.ToString(),
            [SourceKind] = request.SourceKind,
        };
        if (request.UsesCloudStorage)
        {
            parameters[CloudFileId] = request.CloudFileId!;
        }

        if (request.UsesObjectStore)
        {
            parameters[ObjectStoreUri] = request.ObjectStoreUri!;
            parameters[ObjectStoreETag] = request.ObjectStoreETag!;
        }

        if (request.LoadMode == ImportLoadMode.Replace)
        {
            parameters[EarlierOverwriteExisting] = "true";
        }
        AddIfPresent(parameters, ObjectStoreConnectionId, request.ObjectStoreConnectionId);
        AddIfPresent(parameters, ObjectStoreContentType, request.ObjectStoreContentType);
        AddIfPresent(parameters, TargetSchema, request.TargetSchema);
        AddIfPresent(parameters, TargetSrid, request.TargetSrid?.ToString(CultureInfo.InvariantCulture));
        AddIfPresent(parameters, SourceSrid, request.SourceSrid?.ToString(CultureInfo.InvariantCulture));
        AddIfPresent(parameters, DatumTransformationName, request.DatumTransformationName);
        AddIfPresent(parameters, SourceLayer, request.SourceLayer);
        AddIfPresent(parameters, CsvEncoding, request.CsvOptions?.Encoding);
        AddIfPresent(parameters, CsvLongitudeColumn, request.CsvOptions?.LongitudeColumn);
        AddIfPresent(parameters, CsvLatitudeColumn, request.CsvOptions?.LatitudeColumn);
        AddIfPresent(parameters, DatumTransformationWkid, request.DatumTransformationWkid?.ToString(CultureInfo.InvariantCulture));
        AddIfPresent(parameters, CoordinateEpoch, request.CoordinateEpoch?.ToString("R", CultureInfo.InvariantCulture));
        AddIfPresent(parameters, KeyColumns, request.KeyColumns.Count == 0 ? null : string.Join(',', request.KeyColumns));
        AddIfPresent(parameters, SourceUrl, request.SourceUrl);
        AddIfPresent(parameters, UploadId, request.UploadId);
        AddIfPresent(parameters, AppendOnceId, request.AppendOnceId);
        AddIfPresent(parameters, OperationInstanceId, request.OperationInstanceId);
        AddIfPresent(parameters, CorrelationId, request.CorrelationId);
        AddIfPresent(parameters, AuditId, request.AuditId);
        AddIfPresent(parameters, ProposalId, request.ProposalId);
        AddIfPresent(parameters, RequestedBy, request.RequestedBy);
        AddIfPresent(parameters, RequestedByType, request.RequestedByType?.ToString());
        AddIfPresent(parameters, RequestedByName, request.RequestedByName);
        AddIfPresent(parameters, RequestedBySubject, request.RequestedBySubject);
        AddIfPresent(parameters, TenantId, request.TenantId);
        return parameters;
    }

    public static bool TryParse(
        IReadOnlyDictionary<string, string> parameters,
        out ImportRequest? request,
        out long fileSizeBytes,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        request = null;
        fileSizeBytes = 0;
        error = null;

        var cloudFileId = Get(parameters, CloudFileId);
        var objectStoreUri = Get(parameters, ObjectStoreUri);
        var objectStoreETag = Get(parameters, ObjectStoreETag);
        var fileName = Get(parameters, FileName);
        var tableName = Get(parameters, TableName);
        if (fileName is null || tableName is null || (cloudFileId is null && objectStoreUri is null))
        {
            error = $"'{CloudFileId}' or '{ObjectStoreUri}', plus '{FileName}' and '{TableName}', are required.";
            return false;
        }

        if (objectStoreUri is not null && objectStoreETag is null)
        {
            error = $"'{ObjectStoreETag}' is required when '{ObjectStoreUri}' is set.";
            return false;
        }

        var spatialReferences = ParseSpatialReferences(parameters);
        if (spatialReferences.Error is not null)
        {
            error = spatialReferences.Error;
            return false;
        }

        var datum = ParseDatumSelection(parameters);
        if (datum.Error is not null)
        {
            error = datum.Error;
            return false;
        }

        var (loadMode, loadModeError) = ParseLoadMode(parameters);
        if (loadModeError is not null)
        {
            error = loadModeError;
            return false;
        }

        _ = long.TryParse(Get(parameters, FileSizeBytes), NumberStyles.Integer, CultureInfo.InvariantCulture, out fileSizeBytes);

        request = new ImportRequest
        {
            CloudFileId = objectStoreUri is null ? cloudFileId : null,
            ObjectStoreUri = objectStoreUri,
            ObjectStoreETag = objectStoreETag,
            ObjectStoreConnectionId = Get(parameters, ObjectStoreConnectionId),
            ObjectStoreContentType = Get(parameters, ObjectStoreContentType),
            FileName = fileName,
            TableName = tableName,
            TargetSchema = Get(parameters, TargetSchema),
            SourceSrid = spatialReferences.Source,
            DatumTransformationWkid = datum.Wkid,
            DatumTransformationName = Get(parameters, DatumTransformationName),
            SourceLayer = Get(parameters, SourceLayer),
            CsvOptions = CarriedCsvOptions(Get(parameters, CsvEncoding), Get(parameters, CsvLongitudeColumn), Get(parameters, CsvLatitudeColumn)),
            CoordinateEpoch = datum.Epoch,
            TargetSrid = spatialReferences.Target,
            LoadMode = loadMode,
            KeyColumns = Get(parameters, KeyColumns) is { } keys
                ? keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [],
            SourceKind = Get(parameters, SourceKind) ?? "cloud-file",
            SourceUrl = Get(parameters, SourceUrl),
            UploadId = Get(parameters, UploadId),
            AppendOnceId = Get(parameters, AppendOnceId),
            OperationInstanceId = Get(parameters, OperationInstanceId),
            CorrelationId = Get(parameters, CorrelationId),
            AuditId = Get(parameters, AuditId),
            ProposalId = Get(parameters, ProposalId),
            RequestedBy = Get(parameters, RequestedBy),
            RequestedByType = Enum.TryParse<AuditActorType>(Get(parameters, RequestedByType), out var requestedByType)
                ? requestedByType
                : null,
            RequestedByName = Get(parameters, RequestedByName),
            RequestedBySubject = Get(parameters, RequestedBySubject),
            TenantId = Get(parameters, TenantId),
        };
        return true;
    }

    private static (int? Source, int? Target, string? Error) ParseSpatialReferences(
        IReadOnlyDictionary<string, string> parameters)
    {
        int? source = null;
        int? target = null;
        foreach (var key in new[] { SourceSrid, TargetSrid })
        {
            if (Get(parameters, key) is not { } text)
            {
                continue;
            }

            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return (null, null, $"'{key}' is not an integer.");
            }

            if (key == SourceSrid)
            {
                source = value;
            }
            else
            {
                target = value;
            }
        }

        return (source, target, null);
    }

    private static (int? Wkid, double? Epoch, string? Error) ParseDatumSelection(
        IReadOnlyDictionary<string, string> parameters)
    {
        int? datumTransformationWkid = null;
        if (Get(parameters, DatumTransformationWkid) is { } wkidText)
        {
            if (!int.TryParse(wkidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wkid) || wkid <= 0)
            {
                return (null, null, $"'{DatumTransformationWkid}' must be a positive WKID.");
            }

            datumTransformationWkid = wkid;
        }

        double? coordinateEpoch = null;
        if (Get(parameters, CoordinateEpoch) is { } epochText)
        {
            if (!double.TryParse(epochText, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch) || !double.IsFinite(epoch))
            {
                return (null, null, $"'{CoordinateEpoch}' must be a finite decimal year.");
            }

            coordinateEpoch = epoch;
        }

        return (datumTransformationWkid, coordinateEpoch, null);
    }

    // A job queued with the earlier overwrite flag off stored Replace for an import that never asked to replace a table.
    private static (ImportLoadMode Mode, string? Error) ParseLoadMode(IReadOnlyDictionary<string, string> parameters)
    {
        if (Get(parameters, LoadMode) is not { } loadModeText)
        {
            return (ImportLoadMode.CreateOnly, null);
        }

        if (!Enum.TryParse(loadModeText, ignoreCase: false, out ImportLoadMode loadMode) || !Enum.IsDefined(loadMode))
        {
            return (ImportLoadMode.CreateOnly, $"'{LoadMode}' value '{loadModeText}' is not a known load mode.");
        }

        var replaceWasNotAsked = loadMode == ImportLoadMode.Replace
            && Get(parameters, EarlierOverwriteExisting) is { } overwrite
            && !string.Equals(overwrite, "true", StringComparison.OrdinalIgnoreCase);
        return (replaceWasNotAsked ? ImportLoadMode.CreateOnly : loadMode, null);
    }

    private static CsvImportOptions? CarriedCsvOptions(string? encoding, string? longitudeColumn, string? latitudeColumn)
        => encoding is null && longitudeColumn is null && latitudeColumn is null
            ? null
            : new CsvImportOptions { Encoding = encoding, LongitudeColumn = longitudeColumn, LatitudeColumn = latitudeColumn };

    private static string? Get(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static void AddIfPresent(Dictionary<string, string> parameters, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parameters[key] = value;
        }
    }
}
