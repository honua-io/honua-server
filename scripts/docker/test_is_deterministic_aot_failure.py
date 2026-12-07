import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parent / "is-deterministic-aot-failure.sh"


class TestIsDeterministicAotFailure(unittest.TestCase):
    def _run_with_log(self, content: str) -> int:
        with tempfile.NamedTemporaryFile("w", encoding="utf-8", delete=True) as handle:
            handle.write(content)
            handle.flush()
            result = subprocess.run(["sh", str(SCRIPT), handle.name], check=False)
            return result.returncode

    def test_detects_ilc_trim_and_aot_errors(self) -> None:
        log = (
            "ILC : Trim analysis error IL2026: FeatureWriteAuditDetails.ObjectIds: "
            "Using member 'JsonArray.Add<JsonValue>(JsonValue)'\n"
            "ILC : AOT analysis error IL3050: FeatureWriteAuditDetails.ObjectIds\n"
        )
        self.assertEqual(self._run_with_log(log), 0)

    def test_detects_roslyn_compile_time_il_and_cs_errors(self) -> None:
        self.assertEqual(
            self._run_with_log("FeatureWriteAuditDetails.cs(40,13): error IL2026: RequiresUnreferencedCode\n"),
            0,
        )
        self.assertEqual(
            self._run_with_log("FeatureWriteAuditDetails.cs(40,13): error IL3050: RequiresDynamicCode\n"),
            0,
        )
        self.assertEqual(
            self._run_with_log("Program.cs(10,5): error CS0103: The name 'x' does not exist\n"),
            0,
        )

    def test_allows_retry_on_transient_oom_network_and_allowlisted_warnings(self) -> None:
        oom_log = (
            "Microsoft.NETCore.Native.targets(363,5): error MSB3073: "
            'The command ".../ilc" @"Honua.Server.ilc.rsp" exited with code -1.\n'
        )
        self.assertEqual(self._run_with_log(oom_log), 1)

        warning_log = "ILC : Trim analysis warning IL2104: Assembly 'Foo' produced trim warnings.\n"
        self.assertEqual(self._run_with_log(warning_log), 1)

        nuget_log = "error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.\n"
        self.assertEqual(self._run_with_log(nuget_log), 1)

        self.assertEqual(self._run_with_log(""), 1)

    def test_allows_retry_when_log_is_missing(self) -> None:
        result = subprocess.run(["sh", str(SCRIPT), "/nonexistent/aot-publish.log"], check=False)
        self.assertEqual(result.returncode, 1)


if __name__ == "__main__":
    unittest.main()
