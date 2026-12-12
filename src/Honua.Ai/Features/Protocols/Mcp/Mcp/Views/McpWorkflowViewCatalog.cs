// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.Views;

internal static class McpWorkflowViewCatalog
{
    public const string DefaultViewName = "default";

    public const string SetupViewName = "setup";

    public const string ConfigureViewName = "configure";

    public const string FoldersViewName = "folders";

    public const string OperateViewName = "operate";

    public const string AnalyzeViewName = "analyze";

    public const string ReviewViewName = "review";

    public const string MetadataViewName = "metadata";

    public const string AccessViewName = "access";

    public const string ExportsViewName = "exports";

    public static McpWorkflowViewDefinition Default { get; } = new()
    {
        Name = DefaultViewName,
        Title = "Bounded discovery workflow",
        Description = "The default bounded search, describe, propose, execute, and inspect surface.",
        Revision = "default.v2",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "discover",
                Title = "Search and describe",
                Description = "Find capabilities and entities, then inspect canonical layer metadata.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_capabilities"),
                    McpWorkflowViewMemberRule.Exact("honua_resolve_entity"),
                    McpWorkflowViewMemberRule.Exact("honua_supported_operation_kinds"),
                    McpWorkflowViewMemberRule.Exact("honua_list_layers"),
                    McpWorkflowViewMemberRule.Exact("honua_describe_layer"),
                    McpWorkflowViewMemberRule.Exact("honua_query_features"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "propose-execute",
                Title = "Propose and execute",
                Description = "Compile, validate and dry-run a bounded plan, propose running it for one human approval, and inspect the job.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_plan_analysis"),
                    McpWorkflowViewMemberRule.Exact("honua_validate_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_dry_run_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_execute_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_list_jobs"),
                    McpWorkflowViewMemberRule.Exact("honua_get_job_results"),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Setup { get; } = new()
    {
        Name = SetupViewName,
        Title = "Terminal setup workflow",
        Description =
            "The bounded server-authored path from a cold server to a saved, reopenable map or dashboard with a "
            + "submitted publication: confirm readiness, connect and import a source, publish it as a service and "
            + "layer, verify access, apply canonical style and render, run bounded geoprocessing, compose and save "
            + "Studio maps/dashboards, then submit a publication and poll its status. Select this view to receive "
            + "only the descriptors that path needs; the full paginated catalog is an explicit escape hatch.",
        Revision = "setup.v7",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "readiness",
                Title = "Readiness",
                Description =
                    "Confirm what this server can do right now and resolve human names to canonical identifiers "
                    + "before acting.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_capabilities"),
                    McpWorkflowViewMemberRule.Exact("honua_resolve_entity"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "connect-import",
                Title = "Connect and import",
                Description = "Bring a source dataset or connection onto the server.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connection_tables_list"),
                    McpWorkflowViewMemberRule.Exact("honua_ingest_dataset"),
                    McpWorkflowViewMemberRule.Exact("honua_ingest_job_artifact"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "publish",
                Title = "Publish service and layer",
                Description = "Publish imported data as an addressable service and layer.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_publish_service"),
                    McpWorkflowViewMemberRule.Exact("honua_publish_result"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "verify-access",
                Title = "Verify access",
                Description =
                    "Prove the published service is reachable and returns the expected layers and features.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_layers"),
                    McpWorkflowViewMemberRule.Exact("honua_describe_layer"),
                    McpWorkflowViewMemberRule.Exact("honua_query_features"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "style-render",
                Title = "Canonical style and render",
                Description = "Read and apply canonical styling, then render a map image to confirm the result.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_get_style"),
                    McpWorkflowViewMemberRule.Exact("honua_apply_style_preset"),
                    McpWorkflowViewMemberRule.Exact("honua_render_map"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "geoprocessing",
                Title = "Bounded geoprocessing",
                Description =
                    "Plan, validate and dry-run a bounded analysis, propose running it for one human approval, then track the job and read its results.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_plan_analysis"),
                    McpWorkflowViewMemberRule.Exact("honua_validate_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_dry_run_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_execute_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_list_jobs"),
                    McpWorkflowViewMemberRule.Exact("honua_get_job_results"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "compose",
                Title = "Compose and save maps and dashboards",
                Description =
                    "Create, edit, validate, preview, save and reopen a Studio map or dashboard draft: layers, "
                    + "styles, visibility, view, widgets, interactions and controls.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_studio_create_draft"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_validate_draft"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_get_draft"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_update_draft"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_preview_draft"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_save_version"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_get_version"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_list_items"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_list_versions"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_reopen_version"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_add_layer"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_remove_layer"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_set_layer_style"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_set_layer_visibility"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_set_view"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_add_widget"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_remove_widget"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_bind_interaction"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_remove_interaction"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_add_control"),
                    McpWorkflowViewMemberRule.Exact("honua_studio_remove_control"),

                    // Package review uses a separate view to keep this view within its 128 KiB descriptor budget.
                    McpWorkflowViewMemberRule.Exact("honua_create_map"),
                    McpWorkflowViewMemberRule.Exact("honua_create_app"),
                ],

                // Publication submit belongs to the publication stage below even
                // though it shares the studio_ family prefix.
                Exclusions = [McpWorkflowViewMemberRule.Exact("honua_studio_propose_publication")],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "publication",
                Title = "Submit publication and poll status",
                Description =
                    "Record publication intent on the saved draft, submit the governed operation proposal, and "
                    + "poll what the server will accept and what happened.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_studio_propose_publication"),
                    McpWorkflowViewMemberRule.Exact("honua_supported_operation_kinds"),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Configure { get; } = new()
    {
        Name = ConfigureViewName,
        Title = "Configure and publish",
        Description =
            "The bounded path an admin uses to connect or ingest data, publish a layer, set access, "
            + "style and render a map. Use the setup view for Studio authoring and publication. Select folders, metadata, "
            + "access or exports to organize folders, edit metadata, manage keys and grants, or export a Layer as files.",
        Revision = "configure.v6",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "inspect",
                Title = "Inspect dataset",
                Description = "Read supported formats and limits, preview a file or URL, and validate a connection table before publishing.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_admin_import_formats"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_import_limits"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_import_preview"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_import_preview_url"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_tables_validate"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "admin",
                Title = "Closed admin roster",
                Description = "Read server status and API-key grants, then create, test, import, publish, set access, "
                    + "and delete an imported table that was never published.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_admin_server_status"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_api_key_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_api_key_effective_permissions"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connection_tables_list"),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.services.list")),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("folder.list")),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_create"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_test"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_import_upload_object"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_import_upload_url"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_publish"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_tables_delete"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_access_policy_set"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "connect-import",
                Title = "Connect and import",
                Description = "Job status and result discovery; propose inline CSV or GeoJSON ingest, up to 4 MB, or a job artifact import, "
                    + "each for one human approval.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_jobs"),
                    McpWorkflowViewMemberRule.Exact("honua_get_job_results"),
                    McpWorkflowViewMemberRule.Exact("honua_ingest_dataset"),
                    McpWorkflowViewMemberRule.Exact("honua_ingest_job_artifact"),
                    McpWorkflowViewMemberRule.Exact("honua_op_dataset_stage_preview"),
                    McpWorkflowViewMemberRule.Exact("honua_op_dataset_stage_import"),
                    McpWorkflowViewMemberRule.Exact("honua_op_dataset_stage_discard"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "publish",
                Title = "Publish",
                Description = "Publish a service or an analysis result.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_publish_service"),
                    McpWorkflowViewMemberRule.Exact("honua_publish_result"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "verify-access",
                Title = "Verify access",
                Description = "List, describe, and query the published layers.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_layers"),
                    McpWorkflowViewMemberRule.Exact("honua_describe_layer"),
                    McpWorkflowViewMemberRule.Exact("honua_query_features"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "style-render",
                Title = "Style and render",
                Description = "Read a style, apply a preset, and render a PNG.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_get_style"),
                    McpWorkflowViewMemberRule.Exact("honua_apply_style_preset"),
                    McpWorkflowViewMemberRule.Exact("honua_render_map"),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Exports { get; } = new()
    {
        Name = ExportsViewName,
        Title = "Export as files",
        Description =
            "Export a Layer as PMTiles and GeoParquet files, list and read Exports, or unpublish one. "
            + "An export or unpublish files a proposal for human approval; poll the Export until ready or failed.",
        Revision = "exports.v1",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "export",
                Title = "Export as files",
                Description = "Find the Layer, start its Export, then read the Export until ready or failed.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_layers"),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.exports.list")),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.exports.get")),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.exports.create")),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.exports.delete")),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Metadata { get; } = new()
    {
        Name = MetadataViewName,
        Title = "Service and layer metadata",
        Description =
            "Read and edit service and layer metadata: descriptions, discovery metadata, field schema, display, popup and time info. "
            + "An agent's edits file a proposal for human approval. Select access for keys, roles and grants.",
        Revision = "metadata.v1",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "read",
                Title = "Read metadata",
                Description = "Find the service and layer, then read its schema and settings.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_layers"),
                    McpWorkflowViewMemberRule.Exact("honua_describe_layer"),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.services.list")),
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_settings_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connections_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_connection_layers_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_fields_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_display_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_popup_info_get"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "edit",
                Title = "Edit metadata",
                Description = "Set discovery metadata, field schema, display, popup and time info.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_layer_metadata_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_metadata_service_discovery_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_timeinfo_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_metadata_layer_discovery_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_fields_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_display_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_layer_popup_info_set"),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Access { get; } = new()
    {
        Name = AccessViewName,
        Title = "Access and grants",
        Description =
            "Read API keys, roles, users and their effective permissions, then set service access, role grants, "
            + "user roles or key restrictions. An agent's changes file a proposal for human approval. Listing grants no authority.",
        Revision = "access.v1",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "read",
                Title = "Read access",
                Description = "List keys, roles and users and read what each one is allowed to do.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_admin_api_key_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_api_key_effective_permissions"),
                    McpWorkflowViewMemberRule.Exact(PublishedOperationTool.ProjectName("admin.services.list")),
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_settings_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_role_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_role_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_role_permissions_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_user_list"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_user_get"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_user_effective_permissions"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "grant",
                Title = "Change access",
                Description = "Set a service access policy, a role's permissions, a user's roles, or an API key's restrictions, or revoke a key.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_access_policy_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_role_permissions_set"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_user_roles_update"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_api_key_update_restrictions"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_api_key_revoke"),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Folders { get; } = new()
    {
        Name = FoldersViewName,
        Title = "Organize folders and services",
        Description =
            "List folders and services, create, rename or delete a folder, and move a service. "
            + "Select configure to publish data or set service access. Listing grants no authority.",
        Revision = "folders.v1",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "folders",
                Title = "Folder management",
                Description = "Discover folder membership and submit canonical folder and service-move operations.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_folders"),
                    McpWorkflowViewMemberRule.Exact("honua_admin_services_list"),
                    McpWorkflowViewMemberRule.Exact("honua_create_folder"),
                    McpWorkflowViewMemberRule.Exact("honua_update_folder"),
                    McpWorkflowViewMemberRule.Exact("honua_delete_folder"),
                    McpWorkflowViewMemberRule.Exact("honua_move_service"),
                ],
            },
        ],
    };

    public static McpWorkflowViewDefinition Operate { get; } = new()
    {
        Name = OperateViewName,
        Title = "Operate",
        Description =
            "Read health, findings, events, release status, and deploy operations; investigate or cancel a job; "
            + "then propose one finding, an upgrade, or a rollback.",
        Revision = "operate.v3",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "observe",
                Title = "Observe",
                Description = "Read the operational evidence an admin can see without a second operator.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_ops_health"),
                    McpWorkflowViewMemberRule.Exact("honua_ops_findings"),
                    McpWorkflowViewMemberRule.Exact("honua_operate_events"),
                    McpWorkflowViewMemberRule.Exact("honua_alert_events"),
                    McpWorkflowViewMemberRule.Exact("honua_platform_release_status"),
                    McpWorkflowViewMemberRule.Exact("honua_deploy_operations"),
                    McpWorkflowViewMemberRule.Exact("honua_supported_operation_kinds"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "investigate",
                Title = "Investigate a job",
                Description = "List jobs, diagnose a failure, read its evidence, and propose cancelling a running job. "
                    + "Cancel needs the job's owner or an admin, and a person approves it.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_list_jobs"),
                    McpWorkflowViewMemberRule.Exact("honua_diagnose_job"),
                    McpWorkflowViewMemberRule.Exact("honua_job_evidence"),
                    McpWorkflowViewMemberRule.Exact("honua_cancel_job"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "release",
                Title = "Propose an upgrade or rollback",
                Description = "Propose platform release convergence or a rollback. Each proposal waits for approval.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_propose_platform_release_convergence"),
                    McpWorkflowViewMemberRule.Exact("honua_propose_rollback"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "remediate",
                Title = "Propose a finding",
                Description = "An admin applies one finding they just proposed. A non-admin proposal waits.",
                Rules = [McpWorkflowViewMemberRule.Exact("honua_propose_finding")],
            },
        ],
    };

    public static McpWorkflowViewDefinition Analyze { get; } = new()
    {
        Name = AnalyzeViewName,
        Title = "Analyze",
        Description =
            "Ground a question, hand-author a plan when honua_plan_analysis returns engine fixture, "
            + "then validate, execute, and read the job.",
        Revision = "analyze.v2",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "ground",
                Title = "Ground",
                Description = "Resolve layers, features, STAC scenes, an address, and the caller's intent.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_ground_candidates"),
                    McpWorkflowViewMemberRule.Exact("honua_clarify_intent"),
                    McpWorkflowViewMemberRule.Exact("honua_list_layers"),
                    McpWorkflowViewMemberRule.Exact("honua_query_features"),
                    McpWorkflowViewMemberRule.Exact("honua_geocode_address"),
                    McpWorkflowViewMemberRule.Exact("honua_search_stac"),
                ],
            },
            new McpWorkflowViewStageDefinition
            {
                Id = "plan",
                Title = "Plan and execute",
                Description = "Validate a plan and propose running it; once a person approves, read its results. A published-layer buffer is analytics.buffer-aggregate.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_plan_analysis"),
                    McpWorkflowViewMemberRule.Exact("honua_validate_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_dry_run_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_execute_plan"),
                    McpWorkflowViewMemberRule.Exact("honua_start_process"),
                    McpWorkflowViewMemberRule.Exact("honua_list_jobs"),
                    McpWorkflowViewMemberRule.Exact("honua_get_job_results"),
                    McpWorkflowViewMemberRule.Exact("honua_cancel_job"),
                ],
            },
        ],
    };

    // Package review is not placed on setup because those descriptors push that view past the 128 KiB aggregate ceiling.
    public static McpWorkflowViewDefinition Review { get; } = new()
    {
        Name = ReviewViewName,
        Title = "Review a package",
        Description =
            "Validate or preview a map, app, or other supported package. The review is read-only "
            + "and does not execute or publish. Listing grants no authority.",
        Revision = "review.v1",
        Stages =
        [
            new McpWorkflowViewStageDefinition
            {
                Id = "package-review",
                Title = "Read-only package review",
                Description = "Inspect a package and return the canonical review. An anonymous caller is still refused.",
                Rules =
                [
                    McpWorkflowViewMemberRule.Exact("honua_validate_package"),
                    McpWorkflowViewMemberRule.Exact("honua_preview_package"),
                ],
            },
        ],
    };

    public static IReadOnlyDictionary<string, McpWorkflowViewDefinition> All { get; } =
        new Dictionary<string, McpWorkflowViewDefinition>(StringComparer.Ordinal)
        {
            [Default.Name] = Default,
            [Setup.Name] = Setup,
            [Configure.Name] = Configure,
            [Folders.Name] = Folders,
            [Metadata.Name] = Metadata,
            [Access.Name] = Access,
            [Exports.Name] = Exports,
            [Operate.Name] = Operate,
            [Analyze.Name] = Analyze,
            [Review.Name] = Review,
        };

    public static IReadOnlyList<string> Names { get; } =
        All.Keys.OrderBy(static n => n, StringComparer.Ordinal).ToArray();

    public static McpWorkflowViewDefinition? Find(string? name) =>
        name is null ? null : All.GetValueOrDefault(name);
}
