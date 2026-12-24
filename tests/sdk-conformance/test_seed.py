# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks that tie the seed to the scenario list.

Set SDK_CONFORMANCE_DSN to a migrated database to run the seed as well; without it those tests skip.
"""

from __future__ import annotations

import copy
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from assertions import ScenarioRun, failures, parameter_combinations  # noqa: E402
from json_schema import load_json  # noqa: E402
from process_runs import hash_of  # noqa: E402
import seed  # noqa: E402

SCENARIOS = load_json(seed.SCENARIOS_PATH.read_text(encoding="utf-8"))
DSN = os.environ.get("SDK_CONFORMANCE_DSN")
AUXILIARY_TABLES = ("attachments", "replicas", "replica_conflicts")
CATALOG_LAYER = re.compile(r"^    \((\d+), '(\w+)', +'[^']+', +'\w+', \d+, (?:NULL|'\w+')\),?$", re.MULTILINE)


def seeded_layers():
    catalog = (SUITE_DIR / "seed/catalog.sql").read_text(encoding="utf-8")
    return {name: int(layer_id) for layer_id, name in CATALOG_LAYER.findall(catalog)}


class SeedDefinitionTests(unittest.TestCase):
    def test_every_layer_a_scenario_names_is_created_by_the_seed(self):
        named = {layer for scenario in SCENARIOS["scenarios"] for layer in scenario["layers"]}
        self.assertEqual(set(), named - seeded_layers().keys())

    def test_declared_layers_are_the_seeded_layers(self):
        stored = seeded_layers()
        crossed = {"crossed_first": stored["crossed_second"], "crossed_second": stored["crossed_first"]}
        counted = {name: number for number, name in enumerate(("process_points", "process_zones", "process_empty"))}
        self.assertEqual({**stored, **crossed, **counted}, {layer["name"]: layer["id"] for layer in SCENARIOS["layers"]})

    def test_metadata_function_is_found_in_the_shared_seed(self):
        self.assertTrue(seed.metadata_function_sql().endswith("$$;"))


@unittest.skipUnless(DSN, "SDK_CONFORMANCE_DSN is not set")
class SeededDatabaseTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import psycopg

        cls.connection = psycopg.connect(DSN, autocommit=True)
        cls.addClassCleanup(cls.connection.close)
        seed.require_test_database(cls.connection)
        cls.started = cls.connection.execute("SELECT clock_timestamp()").fetchone()[0]
        cls.answer_key = seed.seed(cls.connection, SCENARIOS)

    def fetch(self, query):
        return self.connection.execute(query).fetchone()[0]

    def layer_fingerprint(self, layer_id):
        return self.fetch(
            "SELECT md5(string_agg(concat_ws('|', objectid, attributes, ST_AsEWKT(geometry)), ',' ORDER BY objectid)) "
            f"FROM honua.features WHERE layer_id = {layer_id}")

    def test_the_seed_leaves_statistics_on_the_tables_it_fills(self):
        analyzed = self.connection.execute(
            "SELECT relname FROM pg_stat_user_tables WHERE last_analyze >= %s "
            "AND relname IN ('features', 'feature_changes') ORDER BY relname", (self.started,)).fetchall()
        self.assertEqual(analyzed, [("feature_changes",), ("features",)])

    def test_answer_key_matches_the_scenario_list(self):
        seed.verify_against_scenarios(self.answer_key, SCENARIOS)

    def test_empty_observations_fail_every_scenario(self):
        empty = {"boolean": False, "integer": 0, "number": 0, "string": "", "json": None}
        for scenario in SCENARIOS["scenarios"]:
            has_alternatives = any("anyOf" in assertion for assertion in scenario["assertions"])
            for parameters in parameter_combinations(scenario):
                for flag in (False, True) if has_alternatives else (False,):
                    with self.subTest(scenario=scenario["id"], parameters=parameters, flag=flag):
                        values = {**empty, "boolean": flag}
                        observed = {name: values.get(item["type"], []) for name, item in scenario["observations"].items()}
                        self.assertTrue(failures(scenario, ScenarioRun(parameters, observed, self.answer_key)))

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

    def test_an_empty_answer_is_refused(self):
        empty_hash = hashlib.sha256(b"").hexdigest()
        for query, member, value in (
                ("combined", "count", 0), ("polygon1200", "count", 0), ("everyTenthId", "count", 0), ("group3", "count", 0),
                ("polygon1200", "idsSha256", empty_hash), ("everyTenthId", "idsSha256", empty_hash),
                ("combined", "orderedIdsSha256", empty_hash), ("windows64", "evenWindowsIdsSha256", []),
                ("windows64", "evenWindowsIdsSha256", [empty_hash] * 32)):
            with self.subTest(query=query, member=member, value=value):
                broken = copy.deepcopy(self.answer_key)
                broken["queries"][query][member] = value
                with self.assertRaisesRegex(seed.SeedError, f"queries.{query}.{member}, which is empty"):
                    seed.verify_against_scenarios(broken, SCENARIOS)

    def test_a_server_edit_without_effect_is_refused(self):
        for name in ("addedIds", "updatedIds", "deletedIds"):
            for value in (None, []):
                with self.subTest(name=name, value=value):
                    broken = copy.deepcopy(self.answer_key)
                    broken["layers"]["replica"]["afterServerEdit"][name] = value
                    with self.assertRaisesRegex(seed.SeedError, f"left {name} empty"):
                        seed.verify_against_scenarios(broken, SCENARIOS)
        broken = copy.deepcopy(self.answer_key)
        broken["layers"]["replica"]["afterServerEdit"]["updatedStatus"] = "seeded"
        with self.assertRaisesRegex(seed.SeedError, "left the status seeded, expected server-edited"):
            seed.verify_against_scenarios(broken, SCENARIOS)

    def test_a_mismatch_rolls_the_whole_seed_back(self):
        self.connection.execute("UPDATE honua.features SET attributes = attributes || '{\"name\": \"kept\"}' WHERE objectid = 726000001")
        self.addCleanup(seed.reset, self.connection)
        before = self.layer_fingerprint(72006)
        broken = copy.deepcopy(SCENARIOS)
        broken["layers"][0]["rowCount"] += 1
        with self.assertRaisesRegex(seed.SeedError, "points_50k has 50250 rows, expected 50251"):
            seed.seed(self.connection, broken)
        self.assertEqual(before, self.layer_fingerprint(72006))

    def test_the_connected_database_decides_not_the_connection_string(self):
        class AliasedConnection:
            class info:
                dbname = "honua_test"

            def execute(self, _):
                return self

            def fetchone(self):
                return ("honua_latest",)

        with self.assertRaisesRegex(seed.SeedError, "honua_latest does not contain the word test"):
            seed.require_test_database(AliasedConnection())

    def replace_active_metadata(self, document):
        self.connection.execute(
            "UPDATE honua.metadata_v2_snapshots SET document = %s::jsonb WHERE environment = 'Test' AND revision = 1",
            (json.dumps(document),))

    def test_metadata_no_test_seed_created_is_refused_at_any_revision(self):
        self.assertIn(f"'id', '{seed.SEEDED_GRAPH_ID}'", seed.metadata_function_sql())
        with self.connection.transaction(force_rollback=True):
            self.connection.execute("DELETE FROM honua.metadata_v2_current WHERE environment <> 'Test'")
            server_default = {"metadata": {"id": ""}, "resources": [], "services": [{"metadata": {"id": "svc-geoprocessing"}}]}
            self.replace_active_metadata(server_default)
            seed.require_test_database(self.connection)
            for content in ({"resources": [{"metadata": {"id": "roads"}}]}, {"services": [{"metadata": {"id": "svc-roads"}}]},
                            {"roles": ["planner"]}):
                with self.subTest(content):
                    self.replace_active_metadata({**server_default, **content})
                    with self.assertRaisesRegex(seed.SeedError, "Test metadata, which is at revision 1"):
                        seed.require_test_database(self.connection)
        seed.require_test_database(self.connection)

    def test_change_logging_is_on_again_after_the_bulk_load(self):
        with self.connection.transaction(force_rollback=True), self.connection.cursor() as cursor:
            seed.run_script(cursor, "seed/bulk.sql")
            before = self.fetch("SELECT count(*) FROM honua.feature_changes WHERE layer_id = 72006")
            cursor.execute("UPDATE honua.features SET attributes = attributes || '{\"status\": \"logged\"}' WHERE objectid = 726000001")
            self.assertEqual(before + 1, self.fetch("SELECT count(*) FROM honua.feature_changes WHERE layer_id = 72006"))

    def test_every_part_of_the_file_query_changes_its_answer(self):
        def ordered_ids(filters, order="(attributes ->> 'amount')::int, objectid DESC"):
            return self.fetch(f"SELECT array_agg(objectid ORDER BY {order}) FROM honua.features "
                              f"WHERE layer_id = 72008 AND {' AND '.join(filters)}")

        query = self.answer_key["queries"]["combinedInFile"]
        west, south, east, north = query["bbox"]
        observed = "(attributes ->> 'observed_at')::timestamptz"
        filters = [query["where"].replace("category", "attributes ->> 'category'"),
                   f"ST_X(geometry) >= {west}", f"ST_X(geometry) <= {east}",
                   f"ST_Y(geometry) >= {south}", f"ST_Y(geometry) <= {north}",
                   f"{observed} >= '{query['timeFrom']}'", f"{observed} <= '{query['timeTo']}'"]
        answer = ordered_ids(filters)
        self.assertEqual(query["count"], len(answer))
        self.assertEqual(query["orderedIdsSha256"], hashlib.sha256(",".join(map(str, answer)).encode()).hexdigest())
        others = [ordered_ids(filters[:index] + filters[index + 1:]) for index in range(len(filters))]
        others += [ordered_ids([*filters, f"{observed} <> '{query[bound]}'"]) for bound in ("timeFrom", "timeTo")]
        others += [ordered_ids(filters, order) for order in ("objectid DESC", "(attributes ->> 'amount')::int, objectid")]
        for index, other in enumerate(others):
            with self.subTest(index):
                self.assertNotEqual(answer, other)

    def test_vertices_leave_out_the_closing_vertex(self):
        for sample in self.answer_key["layers"]["zones_utm"]["samples"]:
            for name in ("epsg4326", "epsg3857", "epsg26904"):
                self.assertEqual(4, len({tuple(vertex) for vertex in sample[name]}))
                self.assertEqual(4, len(sample[name]))

    def test_the_north_first_squares_are_listed_as_easting_and_northing(self):
        samples = self.answer_key["layers"]["zones_north_first"]["samples"]
        self.assertEqual([[2901000, 7100000], [2902000, 7100000], [2903000, 7100000]],
                         [min(sample["epsg3851"]) for sample in samples])
        for sample in samples:
            self.assertEqual(4, len({tuple(vertex) for vertex in sample["epsg3851"]}))

    def test_an_empty_ordered_id_list_has_the_hash_of_empty_text(self):
        with self.connection.transaction(force_rollback=True), self.connection.cursor() as cursor:
            seed.run_script(cursor, "seed/expected.sql")
            cursor.execute("SELECT pg_temp.ordered_ids_sha256(NULL), pg_temp.ids_sha256(ARRAY[]::bigint[])")
            self.assertEqual((hashlib.sha256(b"").hexdigest(),) * 2, cursor.fetchone())

    def test_a_second_seed_gives_the_same_answer_key(self):
        self.assertEqual(seed.render(self.answer_key), seed.render(seed.seed(self.connection, SCENARIOS)))

    def test_bulk_rows_write_no_change_log_and_synchronized_rows_do(self):
        self.assertEqual(0, self.fetch("SELECT count(*) FROM honua.feature_changes "
                                       "WHERE layer_id BETWEEN 72001 AND 72005 OR layer_id BETWEEN 72008 AND 72023"))
        for layer_id, row_count in ((72006, 100), (72007, 2500)):
            self.assertGreaterEqual(
                self.fetch(f"SELECT count(*) FROM honua.feature_changes WHERE layer_id = {layer_id}"), row_count)

    def test_a_process_that_drops_a_filter_or_the_selection_gives_another_answer(self):
        key = self.answer_key["queries"]["largeAmounts"]
        shown, filtered, selected = "attributes ->> 'visibility' = 'public'", key["where"], "objectid = ANY(%s)"

        def ids(*conditions):
            query = "SELECT objectid FROM (SELECT *, (attributes ->> 'amount')::bigint AS amount FROM honua.features) AS rows "
            rows = self.connection.execute(
                f"{query} WHERE layer_id = 72005 AND {' AND '.join(conditions)} ORDER BY objectid",
                [key["selectedIds"]] if selected in conditions else None)
            return [row[0] for row in rows]

        run = ids(shown, filtered)
        self.assertEqual((key["count"], key["idsSha256"]), (len(run), hashlib.sha256(",".join(map(str, run)).encode()).hexdigest()))
        self.assertEqual(key["matchingIds"], ids(shown, filtered, selected))
        self.assertTrue(key["matchingIds"])
        for conditions in ((shown,), (filtered,)):
            self.assertGreater(len(ids(*conditions)), key["count"])
            self.assertNotEqual(key["matchingIds"], ids(*conditions, selected))
        self.assertGreater(key["count"], len(key["matchingIds"]))

    def test_the_inputs_of_a_process_have_different_answers(self):
        ids = {name: self.answer_key["processes"]["buffer"][name]["idsSha256"]
               for name in ("crossed", "projected", "twoFilters", "selection", "noMatch")}
        ids["filtered"] = self.answer_key["processes"]["project"]["filtered"]["idsSha256"]
        self.assertEqual(len(ids), len(set(ids.values())))

        def stored(*conditions):
            return hash_of(row[0] for row in self.connection.execute(
                "SELECT objectid FROM (SELECT *, (attributes ->> 'amount')::int AS amount FROM honua.features) AS rows "
                f"WHERE layer_id = 72021 AND {' AND '.join(conditions)} ORDER BY objectid"))

        shown, large = "attributes ->> 'visibility' = 'public'", self.answer_key["processes"]["buffer"]["selection"]["where"]
        selected = "objectid BETWEEN 720210001 AND 720210030"
        self.assertEqual((ids["filtered"], ids["twoFilters"], ids["selection"]),
                         (stored(shown), stored(shown, large), stored(shown, large, selected)))
        for lost_one in ((large,), (selected,), (large, selected), (shown, selected)):
            with self.subTest(lost_one):
                self.assertNotIn(stored(*lost_one), ids.values())

    def test_a_process_that_misreads_its_input_gives_another_answer(self):
        processes = self.answer_key["processes"]
        zones = processes["buffer"]["projected"]
        stored_area, stored_vertices = self.connection.execute(
            "SELECT sum(ST_Area(geometry)), sum(ST_NPoints(geometry) - 1) FROM honua.features WHERE layer_id = 72022").fetchone()
        self.assertGreater(zones["areaSum"], stored_area + 100)
        self.assertLess(processes["dissolve"]["projected"]["areaSum"], stored_area - 100)
        simplified = processes["simplify"]["projected"]
        self.assertLess(simplified["vertexCount"], stored_vertices)
        for tolerance in (0, 1, 100):
            other_area, = self.connection.execute(
                "SELECT sum(ST_Area(ST_SimplifyPreserveTopology(geometry, %s))) FROM honua.features WHERE layer_id = 72022",
                (tolerance,)).fetchone()
            self.assertGreater(abs(simplified["areaSum"] - other_area), 100)
        joined = processes["spatialJoin"]
        self.assertLess(joined["twoFilters"]["matchCount"], processes["enrich"]["twoFilters"]["matchCount"])
        self.assertGreater(joined["projected"]["matchCount"], joined["projected"]["count"])

    def test_a_process_result_is_compared_to_a_thousandth_or_a_centimetre(self):
        checks = [check for scenario in SCENARIOS["scenarios"] if scenario["id"] in ("R22", "R23", "R24", "R25", "R28")
                  for check in scenario["assertions"] if "tolerance" in check]
        self.assertEqual(len(checks), 13)
        for check in checks:
            with self.subTest(check["expected"]):
                _, process, name, member = check["expected"]["key"].split(".")
                answer = self.answer_key["processes"][process][name]
                in_degrees = process == "copy" or answer.get("targetSrid") == 4326
                largest = answer[member] / 1000 if member == "areaSum" else 0.0000001 if in_degrees else 0.01
                self.assertLessEqual(check["tolerance"], largest)

    def test_a_process_that_takes_a_layer_id_for_a_stored_one_reads_another_layer(self):
        layers = self.answer_key["layers"]
        for name, other in (("crossed_first", "crossed_second"), ("crossed_second", "crossed_first")):
            with self.subTest(name):
                ids = self.fetch(f"SELECT array_agg(objectid ORDER BY objectid) FROM honua.features WHERE layer_id = {layers[name]['id']}")
                self.assertEqual((layers[other]["count"], layers[other]["idsSha256"]), (len(ids), hash_of(ids)))
                self.assertNotIn(layers[name]["idsSha256"], (layers[other]["idsSha256"], seed.EMPTY_TEXT_SHA256))

    def test_a_layer_with_another_id_or_service_is_refused(self):
        for member, value in (("id", 72010), ("service", "sdk_conformance")):
            with self.subTest(member):
                broken = copy.deepcopy(self.answer_key)
                broken["layers"]["crossed_first"][member] = value
                with self.assertRaisesRegex(seed.SeedError, "differ from the declared layers"):
                    seed.verify_against_scenarios(broken, SCENARIOS)

    def auxiliary_row_counts(self):
        return {table: self.fetch(f"SELECT count(*) FROM honua.{table}") for table in AUXILIARY_TABLES}

    def test_reset_removes_attachments_replicas_and_conflicts(self):
        self.connection.execute(
            "INSERT INTO honua.attachments (feature_id, layer_id, filename, content_type, size, storage_path) "
            "VALUES (726000003, 72006, 'payload.txt', 'text/plain', 1, 'payload.txt')")
        self.connection.execute(
            "INSERT INTO honua.replicas (replica_id, replica_name, service_id, layer_ids) "
            "VALUES ('replica-1', 'replica-1', 'sdk_conformance', ARRAY[72007])")
        self.connection.execute(
            "INSERT INTO honua.replica_conflicts (conflict_id, replica_id, service_id, layer_id, objectid, conflict_type, server_generation) "
            "VALUES ('conflict-1', 'replica-1', 'sdk_conformance', 72007, 727000001, 0, 1)")
        self.assertEqual(dict.fromkeys(AUXILIARY_TABLES, 1), self.auxiliary_row_counts())
        seed.reset(self.connection)
        self.assertEqual(dict.fromkeys(AUXILIARY_TABLES, 0), self.auxiliary_row_counts())

    def test_reset_restores_rows_after_a_server_edit(self):
        before = {layer_id: self.layer_fingerprint(layer_id) for layer_id in (72006, 72007)}
        self.connection.execute("DELETE FROM honua.features WHERE objectid = 726000001")
        seed.server_edit(self.connection)
        self.assertNotEqual(before[72007], self.layer_fingerprint(72007))
        after_edit = self.answer_key["layers"]["replica"]["afterServerEdit"]
        for name, status in (("addedIds", "server-added"), ("updatedIds", "server-edited")):
            self.assertEqual(10, len(after_edit[name]))
            self.assertEqual(after_edit[name], self.fetch(
                "SELECT jsonb_agg(objectid ORDER BY objectid) FROM honua.features "
                f"WHERE layer_id = 72007 AND attributes ->> 'status' = '{status}'"))
        self.assertEqual(
            after_edit["deletedIds"],
            self.fetch(
                "SELECT jsonb_agg(id ORDER BY id) FROM generate_series(727000001, 727002500) AS id "
                "WHERE NOT EXISTS (SELECT 1 FROM honua.features WHERE objectid = id)"))
        seed.reset(self.connection)
        self.assertEqual(before, {layer_id: self.layer_fingerprint(layer_id) for layer_id in before})


if __name__ == "__main__":
    unittest.main()
