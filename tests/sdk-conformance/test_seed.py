# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks that tie the seed to the scenario list.

Set SDK_CONFORMANCE_DSN to a migrated database to run the seed as well; without it those tests skip.
"""

from __future__ import annotations

import copy
import json
import os
from pathlib import Path
import re
import sys
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

import seed  # noqa: E402

SCENARIOS = json.loads(seed.SCENARIOS_PATH.read_text(encoding="utf-8"))
DSN = os.environ.get("SDK_CONFORMANCE_DSN")
CATALOG_LAYER = re.compile(r"^    \((\d+), '(\w+)', +'[^']+', +'\w+', \d+, (?:NULL|'\w+')\),?$", re.MULTILINE)


def seeded_layers():
    catalog = (SUITE_DIR / "seed/catalog.sql").read_text(encoding="utf-8")
    return {name: int(layer_id) for layer_id, name in CATALOG_LAYER.findall(catalog)}


class SeedDefinitionTests(unittest.TestCase):
    def test_every_layer_a_scenario_names_is_created_by_the_seed(self):
        named = {layer for scenario in SCENARIOS["scenarios"] for layer in scenario["layers"]}
        self.assertEqual(set(), named - seeded_layers().keys())

    def test_declared_layers_are_the_seeded_layers(self):
        self.assertEqual(seeded_layers(), {layer["name"]: layer["id"] for layer in SCENARIOS["layers"]})

    def test_metadata_function_is_found_in_the_shared_seed(self):
        self.assertTrue(seed.metadata_function_sql().endswith("$$;"))


@unittest.skipUnless(DSN, "SDK_CONFORMANCE_DSN is not set")
class SeededDatabaseTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import psycopg

        cls.connection = psycopg.connect(DSN, autocommit=True)
        cls.addClassCleanup(cls.connection.close)
        cls.answer_key = seed.seed(cls.connection)

    def fetch(self, query):
        return self.connection.execute(query).fetchone()[0]

    def layer_fingerprint(self, layer_id):
        return self.fetch(
            "SELECT md5(string_agg(concat_ws('|', objectid, attributes, ST_AsEWKT(geometry)), ',' ORDER BY objectid)) "
            f"FROM honua.features WHERE layer_id = {layer_id}")

    def test_answer_key_matches_the_scenario_list(self):
        seed.verify_against_scenarios(self.answer_key, SCENARIOS)

    def test_a_wrong_row_count_is_refused(self):
        broken = copy.deepcopy(self.answer_key)
        broken["layers"]["points_50k"]["count"] -= 1
        with self.assertRaisesRegex(seed.SeedError, "points_50k has 50249 rows, expected 50250"):
            seed.verify_against_scenarios(broken, SCENARIOS)

    def test_a_missing_key_is_refused(self):
        broken = copy.deepcopy(self.answer_key)
        del broken["queries"]["combined"]
        with self.assertRaisesRegex(seed.SeedError, "R15 refers to queries.combined"):
            seed.verify_against_scenarios(broken, SCENARIOS)

    def test_a_second_seed_gives_the_same_answer_key(self):
        self.assertEqual(seed.render(self.answer_key), seed.render(seed.seed(self.connection)))

    def test_bulk_rows_write_no_change_log_and_synchronized_rows_do(self):
        self.assertEqual(0, self.fetch("SELECT count(*) FROM honua.feature_changes WHERE layer_id BETWEEN 72001 AND 72005"))
        for layer_id, row_count in ((72006, 100), (72007, 2500)):
            self.assertGreaterEqual(
                self.fetch(f"SELECT count(*) FROM honua.feature_changes WHERE layer_id = {layer_id}"), row_count)

    def test_reset_restores_rows_after_a_server_edit(self):
        before = {layer_id: self.layer_fingerprint(layer_id) for layer_id in (72006, 72007)}
        self.connection.execute("DELETE FROM honua.features WHERE objectid = 726000001")
        seed.server_edit(self.connection)
        self.assertNotEqual(before[72007], self.layer_fingerprint(72007))
        self.assertEqual(
            self.answer_key["layers"]["replica"]["afterServerEdit"]["deletedIds"],
            self.fetch(
                "SELECT jsonb_agg(id ORDER BY id) FROM generate_series(727000001, 727002500) AS id "
                "WHERE NOT EXISTS (SELECT 1 FROM honua.features WHERE objectid = id)"))
        seed.reset(self.connection)
        self.assertEqual(before, {layer_id: self.layer_fingerprint(layer_id) for layer_id in before})


if __name__ == "__main__":
    unittest.main()
