// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Ai.Protocols.Mcp.Location;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed partial class IngestDatasetTool : IMcpApprovedReplayTool
{
    public const string ToolName = "honua_ingest_dataset";

    // Payloads above this cap must use the REST upload, which streams instead of buffering JSON-RPC arguments.
    public const int MaxInlineDataBytes = 4 * 1024 * 1024;

    public const string GeocodeEntitlementKey = GeocodeAddressesTool.EntitlementKey;

    internal const string AddressColumnNotEntitledMessage =
        "'addressColumn' geocodes during ingest and requires the Enterprise edition ('" + GeocodeEntitlementKey
        + "' entitlement), which is not active on this server. Provide coordinate columns "
        + "('longitudeColumn'/'latitudeColumn') or a GeoJSON payload instead, or install a licence that includes '"
        + GeocodeEntitlementKey + "'.";

    public const string ImportedGeometryColumn = "geometry";

    public const string ImportedPrimaryKey = "id";

    private const int GeocodedSourceSrid = 4326;

    internal const string AgentApprovalPolicyRef = "operator.agent.dataset-ingest";

    internal const string AgentApprovalGuidance =
        "Agent dataset ingestion requires one human approval; the call files that proposal.";

    private const string CsvFormat = "csv";
    private const string GeoJsonFormat = "geojson";

    private readonly ILogger<IngestDatasetTool> _logger;

    public IngestDatasetTool(ILogger<IngestDatasetTool> logger)
    {
        _logger = logger;
    }

    public string Name => ToolName;

    public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } =
    [
        ReplayedOperation.DatasetImport,
        ReplayedOperation.DatasetAppend,
        ReplayedOperation.DatasetReplace,
    ];

    public IReadOnlyList<ReplayedOperation> ResolveReplayedOperations(JsonElement arguments)
        => [ReplayedOperation.ForImportLoadMode(ResolveLoadMode(McpApprovedToolCall.StringArgument(arguments, "loadMode")))];

    public string? SourceJobId(JsonElement arguments) => null;

    public McpProposalDescription DescribeProposal(JsonElement arguments)
        => IngestDatasetProposalDescription.Describe(arguments);

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(AgentApprovalPolicyRef, AgentApprovalGuidance);

    public async Task AuthorizeAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        if (!await ImportAdminAuthorization.IsAuthorizedForAnyLoadModeAsync(
                httpContext, principal, cancellationToken).ConfigureAwait(false))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller requires admin write authority to import a dataset.");
        }
    }

    private static async Task AuthorizeLoadModeAsync(
        HttpContext httpContext,
        ImportLoadMode loadMode,
        CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        if (!await ImportAdminAuthorization.IsAuthorizedAsync(
                new ImportAuthorizationRequest(httpContext, principal, loadMode), cancellationToken).ConfigureAwait(false))
        {
            var requirement = loadMode switch
            {
                ImportLoadMode.Replace => "admin write and destructive replace authority",
                ImportLoadMode.Append => "admin write and update authority",
                _ => "admin write and create authority",
            };
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: $"Caller requires {requirement} to import a dataset with loadMode '{loadMode}'.");
        }
    }

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Ingest dataset",
        Description = "Load inline GeoJSON or CSV (up to 4 MB) into a database table for honua_publish_service. "
            + "GeoJSON must be a FeatureCollection with WGS84 (EPSG:4326) lon/lat coordinates per RFC 7946. "
            + "CSV needs a header row and lon/lat columns or a WKT column named wkt/geom/geometry/shape. "
            + "For address-only CSV, first use honua_geocode_addresses, or set addressColumn for server-side geocoding "
            + "(addressColumn requires the Enterprise edition; up to 100 rows). "
            + $"An agent's call files a proposal (up to {McpApprovedToolCall.MaxProposedArgumentsBytes / 1024} KB for the call and its inline data); "
            + "nothing is written until one person approves it. Read honua://proposals/{proposalId} "
            + "until Succeeded for the table. "
            + $"Above {McpApprovedToolCall.MaxProposedArgumentsBytes / 1024} KB for agent proposals (or above 4 MB for direct calls), import from a URL with honua_admin_import_upload_url.",
        InputSchema = McpToolSchemas.IngestDatasetArgumentSchema,
        OutputSchema = McpToolOutputSchemas.IngestDatasetOutputSchema,
        // Destructive because loadMode replace swaps out the rows of a published table once a person approves.
        Annotations = McpToolAnnotationSets.Write("Ingest dataset", destructive: true, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("IngestDataset");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        await McpCentralApprovalGate.EnsureToolAuthorizedAsync(httpContext, this, cancellationToken)
            .ConfigureAwait(false);

        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpIngestDatasetArgument);
        var validated = ValidateArguments(argument);
        var loadMode = ResolveLoadMode(argument.LoadMode);
        await AuthorizeLoadModeAsync(httpContext, loadMode, cancellationToken).ConfigureAwait(false);

        var importService = httpContext.RequestServices.GetService<IFileImportService>();
        if (importService is null)
        {
            return IngestResult(new McpIngestDatasetOutput
            {
                Success = false,
                DatasetName = validated.DatasetName,
                ErrorMessage = "The dataset import service is unavailable (no IFileImportService is registered in this composition)."
            });
        }

        ImportResult importResult;
        using (var dataStream = OpenData(validated))
        {
            var importRequest = AttributeRequester(httpContext, BuildImportRequest(httpContext, new(validated, loadMode), dataStream));
            importResult = await importService.ImportFileAsync(importRequest, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(importResult.ErrorCode, ImportValidationErrorCodes.CsvOptionsInvalid, StringComparison.Ordinal))
        {
            // Option problems (missing columns, geocode row cap) are argument-shaped:
            // surface them as structured invalid_argument so the agent fixes the call.
            throw new GeoprocessingValidationException(
                importResult.ErrorMessage ?? "The CSV import options could not be applied.");
        }

        var output = await ProjectAsync(importResult, validated, httpContext.RequestServices, cancellationToken)
            .ConfigureAwait(false);
        return IngestResult(output);
    }

    public async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposeIngestDataset");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        await McpCentralApprovalGate.EnsureToolAuthorizedAsync(httpContext, this, cancellationToken)
            .ConfigureAwait(false);
        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpIngestDatasetArgument);
        var validated = ValidateArguments(argument);
        var loadMode = ResolveLoadMode(argument.LoadMode);
        await AuthorizeLoadModeAsync(httpContext, loadMode, cancellationToken).ConfigureAwait(false);
        McpApprovedToolCall.EnsureWithinProposalLimit(McpApprovedToolCall.CanonicalArguments(arguments));
        await EnsureImportCanSucceedAsync(httpContext, new(validated, loadMode), cancellationToken).ConfigureAwait(false);
        return await McpApprovedToolCall.ProposeAsync(
            httpContext,
            new McpToolCallProposal
            {
                Tool = this,
                Arguments = arguments,
                NextStep = "Read the proposal until it is Succeeded; its resourceIds name the imported table for honua_publish_service.",
            },
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record InlineImport(ValidatedIngestArguments Arguments, ImportLoadMode LoadMode);

    // A person is asked only about data the import can read and a target that takes it.
    private static async Task EnsureImportCanSucceedAsync(
        HttpContext httpContext, InlineImport import, CancellationToken cancellationToken)
    {
        using var dataStream = OpenData(import.Arguments);
        var request = BuildImportRequest(httpContext, import, dataStream);
        if (httpContext.RequestServices.GetService<IFileImportService>() is not { } importService)
        {
            throw new GeoprocessingPreconditionFailedException("The dataset import service is unavailable, so the import cannot be proposed.");
        }

        if (await importService.CheckImportAsync(request, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            throw new GeoprocessingValidationException($"No proposal was filed: {refusal.ErrorMessage}");
        }
    }

    private static MemoryStream OpenData(ValidatedIngestArguments validated)
        => new(Encoding.UTF8.GetBytes(validated.Data), writable: false);

    private static ImportRequest BuildImportRequest(HttpContext httpContext, InlineImport import, Stream data)
    {
        var validated = import.Arguments;
        return new ImportRequest
        {
            FileStream = data,
            TenantId = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId,
            FileName = $"{validated.DatasetName}.{validated.Format}",
            TableName = validated.DatasetName,
            SourceKind = "mcp-inline",
            SourceSrid = validated.SourceSrid ?? (validated.AddressColumn is not null ? GeocodedSourceSrid : null),
            TargetSrid = validated.TargetSrid,
            LoadMode = import.LoadMode,
            CsvOptions = BuildCsvOptions(httpContext, validated),
        };
    }

    private static ImportRequest AttributeRequester(HttpContext httpContext, ImportRequest request)
        => McpApprovedToolCall.ReplayedProposer(httpContext) is { } agentActorId
            ? ImportRequestActor.StampApprovedAgentRequester(request, agentActorId, httpContext.User)
            : ImportRequestActor.StampRequester(request, httpContext.User);

    private static McpToolsCallResult IngestResult(McpIngestDatasetOutput output)
    {
        var result = McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpIngestDatasetOutput);
        result.IsError = !output.Success;
        return result;
    }

    private static ValidatedIngestArguments ValidateArguments(McpIngestDatasetArgument argument)
    {
        var format = argument.Format?.Trim().ToLowerInvariant();
        if (format is not (CsvFormat or GeoJsonFormat))
        {
            throw new GeoprocessingValidationException("'format' is required and must be \"csv\" or \"geojson\".");
        }

        if (string.IsNullOrWhiteSpace(argument.Data))
        {
            throw new GeoprocessingValidationException("'data' is required and must contain the inline dataset content.");
        }

        var dataByteCount = Encoding.UTF8.GetByteCount(argument.Data);
        if (dataByteCount > MaxInlineDataBytes)
        {
            throw new GeoprocessingValidationException(
                $"'data' is {dataByteCount:N0} bytes, above the {MaxInlineDataBytes:N0}-byte inline cap for this tool. "
                + "Import larger datasets from a URL with honua_admin_import_upload_url instead, "
                + "then publish the resulting table with honua_publish_service.");
        }

        var datasetName = argument.DatasetName?.Trim();
        if (string.IsNullOrWhiteSpace(datasetName) || datasetName.Length > 63 || !DatasetNameRegex().IsMatch(datasetName))
        {
            throw new GeoprocessingValidationException(
                "'datasetName' is required and must be 1-63 characters of letters, digits, or underscores, not starting with a digit.");
        }

        var sourceSrid = argument.SourceSrid;
        if (sourceSrid is <= 0)
        {
            throw new GeoprocessingValidationException("'sourceSrid' must be a positive SRID/WKID.");
        }

        if (argument.TargetSrid is <= 0)
        {
            throw new GeoprocessingValidationException("'targetSrid' must be a positive SRID/WKID.");
        }

        var longitudeColumn = NormalizeOption(argument.LongitudeColumn);
        var latitudeColumn = NormalizeOption(argument.LatitudeColumn);
        var addressColumn = NormalizeOption(argument.AddressColumn);

        if (format is GeoJsonFormat && (longitudeColumn is not null || latitudeColumn is not null || addressColumn is not null))
        {
            throw new GeoprocessingValidationException(
                "'longitudeColumn', 'latitudeColumn', and 'addressColumn' apply to CSV data only; a GeoJSON FeatureCollection carries its own geometry.");
        }

        if (addressColumn is not null && (longitudeColumn is not null || latitudeColumn is not null))
        {
            throw new GeoprocessingValidationException(
                "'addressColumn' and 'longitudeColumn'/'latitudeColumn' are mutually exclusive; specify one geometry source.");
        }

        if ((longitudeColumn is not null) != (latitudeColumn is not null))
        {
            throw new GeoprocessingValidationException(
                "'longitudeColumn' and 'latitudeColumn' must be specified together.");
        }

        return new ValidatedIngestArguments(
            format,
            argument.Data,
            datasetName,
            sourceSrid,
            argument.TargetSrid,
            longitudeColumn,
            latitudeColumn,
            addressColumn);
    }

    private static CsvImportOptions? BuildCsvOptions(HttpContext httpContext, ValidatedIngestArguments validated)
    {
        if (validated.Format is not CsvFormat)
        {
            return null;
        }

        if (validated.AddressColumn is null)
        {
            return validated.LongitudeColumn is null
                ? null
                : new CsvImportOptions
                {
                    LongitudeColumn = validated.LongitudeColumn,
                    LatitudeColumn = validated.LatitudeColumn
                };
        }

        var coordinator = EnsureAddressGeocodingAvailable(httpContext, validated)!;

        var allowFailover = LicenseGate
            .CheckEntitlement(httpContext.RequestServices, GeocodeTool.FailoverEntitlementKey)
            .IsActive;
        // Geocoders answer in WGS 84; the import keeps geocoded points there whatever sourceSrid says.
        return new CsvImportOptions
        {
            AddressColumn = validated.AddressColumn,
            MaxGeocodedRows = LocationToolSchemas.MaxBatchAddresses,
            AddressGeocoder = async (address, cancellationToken) =>
            {
                try
                {
                    var request = new ForwardGeocodeRequest(
                        Query: address,
                        MaxResults: 1,
                        SpatialReferenceWkid: GeocodedSourceSrid);
                    var result = await coordinator
                        .ForwardGeocodeAsync(request, providerName: null, allowFailover, cancellationToken)
                        .ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        return null;
                    }

                    var candidate = result.Data.FirstOrDefault(static c => c.IsMatch && !double.IsNaN(c.X) && !double.IsNaN(c.Y));
                    return candidate is null ? null : new CsvGeocodedAddress(candidate.X, candidate.Y);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                // Intentionally generic: this is a per-row best-effort geocode call during a bulk
                // CSV import; a provider blow-up marks this row as not geocoded (surfaced as a
                // per-row issue) instead of failing the whole import.
                catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
                {
                    return null;
                }
            }
        };
    }

    private static IGeocodeCoordinatorService? EnsureAddressGeocodingAvailable(
        HttpContext httpContext,
        ValidatedIngestArguments validated)
    {
        if (validated.Format is not CsvFormat || validated.AddressColumn is null)
        {
            return null;
        }

        // IGeocodeCoordinatorService is scoped, so it is resolved from the request
        // scope; callers use it within this request's lifetime only.
        var coordinator = httpContext.RequestServices.GetService<IGeocodeCoordinatorService>();
        if (coordinator is null)
        {
            throw new GeoprocessingPreconditionFailedException(
                "Address geocoding is not available on this server, so 'addressColumn' cannot be used. "
                + "Provide coordinate columns (or a GeoJSON payload) instead.");
        }

        var entitlement = LicenseGate.CheckEntitlement(httpContext.RequestServices, GeocodeEntitlementKey);
        if (!entitlement.IsActive)
        {
            throw new GeoprocessingPreconditionFailedException(AddressColumnNotEntitledMessage);
        }

        return coordinator;
    }

    private static async Task<McpIngestDatasetOutput> ProjectAsync(
        ImportResult importResult,
        ValidatedIngestArguments validated,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var rowErrors = importResult.ValidationErrors.Select(static issue => new McpIngestRowError
        {
            Row = issue.FeatureIndex is { } index ? index + 1 : null,
            Code = issue.Code,
            Message = issue.Message,
            Field = issue.Field
        }).ToList();

        if (!importResult.Success)
        {
            return new McpIngestDatasetOutput
            {
                Success = false,
                DatasetName = validated.DatasetName,
                FailedRowCount = importResult.FailedFeatureCount,
                Warnings = importResult.Warnings,
                RowErrors = rowErrors,
                ErrorCode = importResult.ErrorCode,
                ErrorMessage = importResult.ErrorMessage
            };
        }

        var warnings = new List<string>(importResult.Warnings);
        var catalogConnection = await TryResolveCatalogConnectionIdAsync(services, cancellationToken).ConfigureAwait(false);
        if (catalogConnection.ConnectionId is null)
        {
            warnings.Add(catalogConnection.Ambiguous
                ? "More than one registered secure connection matches the server's catalog database, so 'connectionId' is null. "
                    + "Choose the intended connection id from honua_admin_connections_list for honua_publish_service."
                : "No unique registered secure connection could be resolved for the server's catalog database, so 'connectionId' is null. "
                    + "Register a connection for the catalog database and pass its id as connectionId to honua_publish_service.");
        }

        return new McpIngestDatasetOutput
        {
            Success = true,
            DatasetName = validated.DatasetName,
            RowCount = importResult.FeatureCount,
            FailedRowCount = importResult.FailedFeatureCount,
            ConnectionId = catalogConnection.ConnectionId,
            Schema = importResult.Schema,
            Table = importResult.PhysicalTableName ?? importResult.TableName,
            Srid = importResult.StoredSrid,
            SourceSrid = importResult.SourceSrid,
            StoredSrid = importResult.StoredSrid,
            Reprojected = importResult.Reprojected,
            GeometryColumn = ImportedGeometryColumn,
            PrimaryKey = ImportedPrimaryKey,
            LoadMode = importResult.TargetChange is { } change ? JsonNamingPolicy.CamelCase.ConvertName(change.LoadMode.ToString()) : null,
            TargetExisted = importResult.TargetChange?.TargetExisted,
            RowsBefore = importResult.TargetChange?.RowsBefore,
            RowsAfter = importResult.TargetChange?.RowsAfter,
            Warnings = warnings,
            RowErrors = rowErrors
        };
    }

    // Imported tables live in the server's own database, so its built-in connection is the answer
    // whenever it can exist; on a fresh install it is created here rather than on first listing.
    // Lookup failures return a CatalogConnectionMatch with a null connection id so the ingest can still succeed, but cancellation is not swallowed.
    private static async Task<CatalogConnectionMatch> TryResolveCatalogConnectionIdAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (await TryEnsureImportedDataConnectionAsync(services, cancellationToken).ConfigureAwait(false) is { } builtIn)
        {
            return new CatalogConnectionMatch(builtIn.ToString("D"), Ambiguous: false);
        }

        var configuration = services.GetService<IConfiguration>();
        var match = await CatalogConnectionDiscovery.FindUniqueAsync(
            services, configuration?["ConnectionStrings:DefaultConnection"], cancellationToken).ConfigureAwait(false);
        return new CatalogConnectionMatch(match.Connection?.ConnectionId.ToString("D"), match.Ambiguous);
    }

    private static async Task<Guid?> TryEnsureImportedDataConnectionAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            return services.GetService<IImportedDataConnection>() is { } importedData
                ? await importedData.EnsureConnectionIdAsync(cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    private readonly record struct CatalogConnectionMatch(string? ConnectionId, bool Ambiguous);

    private static ImportLoadMode ResolveLoadMode(string? loadMode) => NormalizeOption(loadMode) switch
    {
        null or "createOnly" => ImportLoadMode.CreateOnly,
        "append" => ImportLoadMode.Append,
        "replace" => ImportLoadMode.Replace,
        _ => throw new GeoprocessingValidationException("'loadMode' must be \"createOnly\", \"append\" or \"replace\"."),
    };

    private static string? NormalizeOption(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z")]
    private static partial Regex DatasetNameRegex();

    private sealed record ValidatedIngestArguments(
        string Format,
        string Data,
        string DatasetName,
        int? SourceSrid,
        int? TargetSrid,
        string? LongitudeColumn,
        string? LatitudeColumn,
        string? AddressColumn);
}
