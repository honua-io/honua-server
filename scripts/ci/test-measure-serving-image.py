import gzip
import hashlib
import importlib.util
import io
import json
import tarfile
import tempfile
from pathlib import Path
import unittest
from unittest.mock import patch


class ServingImageMeasurementTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        spec = importlib.util.spec_from_file_location(
            'measurement', Path(__file__).with_name('measure-serving-image.py'))
        cls.measurement = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.measurement)

    def make_oci_archive(self, directory):
        path = Path(directory) / 'image.tar'
        blobs = {}
        def blob(payload):
            digest = 'sha256:' + hashlib.sha256(payload).hexdigest()
            blobs['blobs/sha256/' + digest.split(':')[1]] = payload
            return {'digest': digest, 'size': len(payload)}
        diff_id = 'sha256:' + hashlib.sha256(b'image layer bytes').hexdigest()
        config = blob(json.dumps({'architecture': 'amd64', 'os': 'linux',
                                  'rootfs': {'type': 'layers', 'diff_ids': [diff_id]}}).encode())
        layer = blob(gzip.compress(b'image layer bytes', mtime=0))
        layer['mediaType'] = 'application/vnd.oci.image.layer.v1.tar+gzip'
        manifest = blob(json.dumps({'schemaVersion': 2, 'config': config,
                                    'layers': [layer]}).encode())
        blobs['index.json'] = json.dumps({'manifests': [manifest]}).encode()
        with tarfile.open(path, 'w') as archive:
            for name, payload in blobs.items():
                member = tarfile.TarInfo(name)
                member.size = len(payload)
                archive.addfile(member, io.BytesIO(payload))
        return path, config['digest'], layer['size']

    def run_published_gate(self, directory, files, **options):
        deps = options.get('deps', {'targets': {}})
        size = options.get('size', 100)
        stage = options.get('stage', 'ga')
        with patch('sys.argv', ['measure-serving-image.py', 'registry/server@sha256:' + 'a' * 64,
                               '--published', '--profile', 'postgis', '--verify-jit-boundary',
                               '--default-image', '--release-stage', stage,
                               '--output', str(Path(directory) / 'report.json')]), \
             patch.object(self.measurement, 'inspect_image', return_value={'Id': 'sha256:' + 'b' * 64, 'Size': size}), \
             patch.object(self.measurement, 'measure_registry_image', return_value={'compressed_layer_bytes': 50}), \
             patch.object(self.measurement, 'measure_saved_image', return_value=size), \
             patch.object(self.measurement, 'exported_files', return_value=(files, deps)):
            self.measurement.main()

    def test_published_gate_rejects_excluded_native(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        files['app/libduckdb.so'] = 20
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, 'libduckdb.so'):
                self.run_published_gate(directory, files)

    def test_published_gate_rejects_excluded_runtime_manifest_input(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        deps = json.loads('{"targets": {"net10.0": {"optional/1": {"runtime": {"Honua.MySql.dll": {}}}}}}')
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, 'Honua.MySql.dll'):
                self.run_published_gate(directory, files, deps=deps)

    def test_published_gate_rejects_size_overrun(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, '220000000'):
                self.run_published_gate(directory, files, size=220_000_001)

    def test_published_rc_gate_records_budget_and_accepts_exact_limit(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        with tempfile.TemporaryDirectory() as directory:
            self.run_published_gate(directory, files, size=370_000_000, stage='rc')
            report = json.loads((Path(directory) / 'report.json').read_text())
            self.assertEqual(report['release_stage'], 'rc')
            self.assertEqual(report['size_budget_bytes'], 370_000_000)

    def test_published_rc_gate_rejects_overrun_and_retains_evidence(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, '370000000'):
                self.run_published_gate(directory, files, size=370_000_001, stage='rc')
            report = json.loads((Path(directory) / 'report.json').read_text())
            self.assertEqual(report['bytes'], 370_000_001)

    def test_rc_budget_does_not_relax_ga_budget(self):
        self.measurement.verify_size(370_000_000, 'postgis', 'rc')
        with self.assertRaisesRegex(ValueError, '220000000'):
            self.measurement.verify_size(370_000_000, 'postgis', 'ga')

    def test_published_gate_accepts_store_free_jit_image(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        with tempfile.TemporaryDirectory() as directory:
            self.run_published_gate(directory, files)

    def test_oci_compressed_bytes_are_bound_to_loaded_image(self):
        with tempfile.TemporaryDirectory() as directory:
            path, image_id, layer_size = self.make_oci_archive(directory)
            result = self.measurement.measure_oci_archive(path, image_id)
            self.assertEqual(result['compressed_layer_bytes'], layer_size)
            self.assertEqual(result['config_digest'], image_id)

    def test_oci_archive_for_different_image_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            path, _, _ = self.make_oci_archive(directory)
            with self.assertRaisesRegex(ValueError, 'loaded image'):
                self.measurement.measure_oci_archive(path, 'sha256:' + '0' * 64)

    def test_oci_measurement_accepts_containerd_manifest_image_id(self):
        with tempfile.TemporaryDirectory() as directory:
            path, config_digest, layer_size = self.make_oci_archive(directory)
            with tarfile.open(path) as archive:
                image_id = json.load(archive.extractfile('index.json'))['manifests'][0]['digest']
            result = self.measurement.measure_oci_archive(path, image_id)
            self.assertEqual(result['compressed_layer_bytes'], layer_size)
            self.assertEqual(result['config_digest'], config_digest)

    def test_registry_measurement_accepts_containerd_manifest_image_id(self):
        config_digest = 'sha256:' + 'a' * 64
        layer = {'size': 37, 'mediaType': 'application/vnd.oci.image.layer.v1.tar+gzip'}
        manifest = json.dumps({'config': {'digest': config_digest, 'size': 42}, 'layers': [layer]}).encode()
        image_id = 'sha256:' + hashlib.sha256(manifest).hexdigest()
        index = json.dumps({'manifests': [{'digest': image_id, 'size': len(manifest)}]}).encode()
        for root_payload in (manifest, index):
            with self.subTest(index=root_payload == index):
                root = 'registry.example/server@sha256:' + hashlib.sha256(root_payload).hexdigest()
                responses = [manifest] if root_payload == manifest else [index, manifest]
                with patch.object(self.measurement.subprocess, 'check_output', side_effect=responses):
                    result = self.measurement.measure_registry_image(root, image_id)
                self.assertEqual(result['compressed_layer_bytes'], 37)
                self.assertEqual(result['config_digest'], config_digest)

    def test_registry_measurement_selects_loaded_platform_from_attested_index(self):
        image_id = 'sha256:' + 'a' * 64
        layer = {'size': 37, 'mediaType': 'application/vnd.oci.image.layer.v1.tar+gzip'}
        manifest = json.dumps({'config': {'digest': image_id, 'size': 42}, 'layers': [layer]}).encode()
        child_digest = 'sha256:' + hashlib.sha256(manifest).hexdigest()
        index = json.dumps({'manifests': [{'digest': child_digest, 'size': len(manifest)}]}).encode()
        root = 'registry.example/server@sha256:' + hashlib.sha256(index).hexdigest()
        with patch.object(self.measurement.subprocess, 'check_output', side_effect=[index, manifest]):
            result = self.measurement.measure_registry_image(root, image_id)
        self.assertEqual(result['compressed_layer_bytes'], 37)
        self.assertEqual(result['config_digest'], image_id)

    def test_registry_measurement_rejects_different_loaded_image(self):
        manifest = json.dumps({'config': {'digest': 'sha256:' + 'a' * 64, 'size': 42}, 'layers': []}).encode()
        root = 'registry.example/server@sha256:' + hashlib.sha256(manifest).hexdigest()
        with patch.object(self.measurement.subprocess, 'check_output', return_value=manifest):
            with self.assertRaisesRegex(ValueError, 'loaded image'):
                self.measurement.measure_registry_image(root, 'sha256:' + 'b' * 64)

    def test_registry_measurement_rejects_manifest_checksum_mismatch(self):
        with patch.object(self.measurement.subprocess, 'check_output', return_value=b'{}'):
            with self.assertRaisesRegex(ValueError, 'checksum'):
                self.measurement.measure_registry_image('registry.example/server@sha256:' + 'a' * 64,
                                                        'sha256:' + 'b' * 64)

    def test_compressed_measurement_rejects_empty_or_uncompressed_layers(self):
        image_id = 'sha256:' + 'a' * 64
        for layers in ([], [{'size': 37, 'mediaType': 'application/vnd.oci.image.layer.v1.tar'}]):
            with self.subTest(layers=layers):
                manifest = json.dumps({'config': {'digest': image_id, 'size': 42}, 'layers': layers}).encode()
                with self.assertRaisesRegex(ValueError, 'compressed layers'):
                    self.measurement.compressed_manifest_measurement(manifest, image_id)

    def test_default_image_accepts_exact_uncompressed_budget(self):
        self.measurement.verify_size(220_000_000, 'postgis')

    def test_default_image_rejects_uncompressed_budget_overrun(self):
        with self.assertRaisesRegex(ValueError, '220000000'):
            self.measurement.verify_size(220_000_001, 'postgis')

    def test_full_image_records_size_without_default_budget(self):
        self.measurement.verify_size(711_085_393, 'full')

    def test_default_image_rejects_excluded_store_assembly_in_subdirectory(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        files['app/providers/Honua.DuckDB.dll'] = 20
        with self.assertRaisesRegex(ValueError, 'Honua.DuckDB.dll'):
            self.measurement.verify_files(files, 'postgis')

    def test_default_image_rejects_excluded_native(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        files['app/libduckdb.so'] = 20
        with self.assertRaisesRegex(ValueError, 'libduckdb.so'):
            self.measurement.verify_files(files, 'postgis')

    def test_default_image_rejects_provider_only_transitive_files(self):
        for name in ('Google.Cloud.Storage.V1.dll', 'libsf_mini_core.so'):
            with self.subTest(file=name):
                files = {name: 1 for name in self.measurement.FORMAT_FILES}
                files['app/' + name] = 20
                with self.assertRaises(ValueError):
                    self.measurement.verify_files(files, 'postgis')

    def test_default_image_keeps_file_format_libraries(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        self.measurement.verify_files(files, 'postgis')
        del files['app/libe_sqlite3.so']
        with self.assertRaisesRegex(ValueError, 'libe_sqlite3.so'):
            self.measurement.verify_files(files, 'postgis')

    def test_full_image_requires_all_store_assemblies(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        files.update({'app/' + name: 1 for name in self.measurement.STORE_FILES})
        self.measurement.verify_files(files, 'full')
        del files['app/Honua.MySql.dll']
        with self.assertRaisesRegex(ValueError, 'Honua.MySql.dll'):
            self.measurement.verify_files(files, 'full')

    def test_serving_images_reject_proprietary_oracle_assemblies(self):
        for profile in ('postgis', 'full'):
            for oracle_file in ('Oracle.ManagedDataAccess.dll', 'Honua.Oracle.dll'):
                with self.subTest(profile=profile, file=oracle_file):
                    files = {name: 1 for name in self.measurement.FORMAT_FILES}
                    if profile == 'full':
                        files.update({'app/' + name: 1 for name in self.measurement.STORE_FILES})
                    files['app/' + oracle_file] = 20
                    with self.assertRaisesRegex(ValueError, oracle_file):
                        self.measurement.verify_files(files, profile)

    def test_serving_images_reject_proprietary_oracle_build_inputs(self):
        for profile in ('postgis', 'full'):
            with self.subTest(profile=profile, compilation='jit'):
                evidence = {'assets': {'targets': {}}, 'responses': [], 'compilation': 'jit',
                            'deps': {'targets': {'net11.0': {'Oracle.ManagedDataAccess.Core/23.9.1': {
                                'runtime': {'Oracle.ManagedDataAccess.dll': {}}}}}}}
                with self.assertRaisesRegex(ValueError, 'Oracle.ManagedDataAccess.dll'):
                    self.measurement.verify_build_inputs(evidence, profile)
            with self.subTest(profile=profile, compilation='aot'):
                evidence = {'assets': {'targets': {}}, 'responses': ['Honua.Server.dll\n-r:/app/Honua.Oracle.dll'],
                            'compilation': 'aot'}
                with self.assertRaisesRegex(ValueError, 'Honua.Oracle.dll'):
                    self.measurement.verify_build_inputs(evidence, profile)

    def test_image_rejects_a_runtime_shell(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        files['usr/bin/dash'] = 30
        with self.assertRaisesRegex(ValueError, 'shell'):
            self.measurement.verify_files(files, 'postgis')

    def test_image_rejects_satellite_assemblies(self):
        files = {name: 1 for name in self.measurement.FORMAT_FILES}
        files['app/fr/Microsoft.Data.SqlClient.resources.dll'] = 12
        with self.assertRaisesRegex(ValueError, 'satellite'):
            self.measurement.verify_files(files, 'postgis')

    def test_image_rejects_non_production_settings_files(self):
        for filename in ('appsettings.Development.json', 'appsettings.Test.json'):
            with self.subTest(file=filename):
                files = {name: 1 for name in self.measurement.FORMAT_FILES}
                files['app/' + filename] = 100
                with self.assertRaisesRegex(ValueError, filename):
                    self.measurement.verify_files(files, 'postgis')


    def test_native_aot_requires_compiler_response_evidence(self):
        evidence = {'assets': {'targets': {}}, 'responses': [], 'compilation': 'aot'}
        with self.assertRaisesRegex(ValueError, 'compiler'):
            self.measurement.verify_build_inputs(evidence, 'postgis')

    def test_native_aot_rejects_excluded_assembly_in_compiler_inputs(self):
        evidence = {'assets': {'targets': {}}, 'responses': ['Honua.Server.dll\n-r:/app/Honua.DuckDB.dll'],
                    'compilation': 'aot'}
        with self.assertRaisesRegex(ValueError, 'Honua.DuckDB.dll'):
            self.measurement.verify_build_inputs(evidence, 'postgis')

    def test_jit_rejects_excluded_assembly_in_runtime_manifest(self):
        evidence = {'assets': {'targets': {}}, 'responses': [], 'compilation': 'jit',
                    'deps': {'targets': {'net10.0': {'optional/1': {'runtime': {'Honua.MySql.dll': {}}}}}}}
        with self.assertRaisesRegex(ValueError, 'Honua.MySql.dll'):
            self.measurement.verify_build_inputs(evidence, 'postgis')

    def test_native_aot_accepts_a_store_free_compiler_closure(self):
        evidence = {'assets': {'targets': {}}, 'responses': ['Honua.Server.dll\n-r:/app/Honua.Postgres.dll'],
                    'compilation': 'aot'}
        self.measurement.verify_build_inputs(evidence, 'postgis')


if __name__ == '__main__':
    unittest.main()
