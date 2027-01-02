#!/usr/bin/env python3
"""Unit tests for sync-metadata-v2-compat-seed.py."""

from __future__ import annotations

import importlib.util
from pathlib import Path
import tempfile
import unittest

SCRIPT_PATH = Path(__file__).with_name("sync-metadata-v2-compat-seed.py")
SPEC = importlib.util.spec_from_file_location("sync_metadata_v2_compat_seed", SCRIPT_PATH)
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


SAMPLE_CS = '''namespace Honua.Db.Postgres.Features.Metadata;

internal static class MetadataV2CompatSnapshotSql
{
    internal const string BuildDocumentFromV1Catalog =
        """
            WITH
            catalog_schema AS (
                -- Internal comment stripped from seeds.
                SELECT '__CATALOG_SCHEMA__' AS value
            )
            SELECT jsonb_build_object(
                'environment', @environment::text,
                'schema', (SELECT value FROM catalog_schema)
            )
        """;
}
'''


class SyncMetadataV2CompatSeedTests(unittest.TestCase):
    def test_extract_and_render_strips_comments_and_substitutes_tokens(self) -> None:
        canonical = MODULE.extract_canonical_sql(SAMPLE_CS)
        rendered = MODULE.render_seed_sql(canonical, 8)
        self.assertNotIn("Internal comment", rendered)
        self.assertNotIn("__CATALOG_SCHEMA__", rendered)
        self.assertNotIn("@environment::text", rendered)
        self.assertIn("            SELECT 'honua' AS value", rendered)
        self.assertIn("            'environment', target_environment,", rendered)

    def test_check_fails_on_drift_and_passes_after_write(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            source = root / MODULE.SOURCE_REL_PATH
            source.parent.mkdir(parents=True, exist_ok=True)
            source.write_text(SAMPLE_CS, encoding="utf-8")

            base_sql = root / "tests/seed/base-schema.sql"
            base_sql.parent.mkdir(parents=True, exist_ok=True)
            base_sql.write_text(
                "    LOOP\n"
                f"        {MODULE.BEGIN_MARKER}\n"
                "        SELECT 'stale'::jsonb\n"
                f"        {MODULE.END_MARKER}\n"
                "        INTO snapshot_document;\n",
                encoding="utf-8",
            )

            server_yaml = root / "tests/seed/server.yaml"
            server_yaml.write_text(
                "          LOOP\n"
                f"              {MODULE.BEGIN_MARKER}\n"
                "              SELECT 'stale'::jsonb\n"
                f"              {MODULE.END_MARKER}\n"
                "              INTO snapshot_document;\n",
                encoding="utf-8",
            )

            self.assertEqual(MODULE.main(["--check", "--root", str(root)]), 1)
            self.assertEqual(MODULE.main(["--write", "--root", str(root)]), 0)
            self.assertEqual(MODULE.main(["--check", "--root", str(root)]), 0)

    def test_check_fails_when_markers_are_missing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            source = root / MODULE.SOURCE_REL_PATH
            source.parent.mkdir(parents=True, exist_ok=True)
            source.write_text(SAMPLE_CS, encoding="utf-8")

            for rel_path, _ in MODULE.TARGETS:
                target = root / rel_path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text("SELECT 1;\n", encoding="utf-8")

            errors = MODULE.sync_repository(root, write=False)
            self.assertEqual(len(errors), len(MODULE.TARGETS))

    def test_repository_seeds_match_canonical_sql(self) -> None:
        repo_root = Path(__file__).resolve().parents[2]
        errors = MODULE.sync_repository(repo_root, write=False)
        self.assertEqual(errors, [], "\n".join(errors))


if __name__ == "__main__":
    unittest.main()
