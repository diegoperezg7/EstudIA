"""Contract and orchestration tests. Test doubles are not real inference."""
import importlib.util
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
import wave

loader = importlib.util.spec_from_file_location("benchmark_asr", Path(__file__).with_name("benchmark-asr.py"))
bench = importlib.util.module_from_spec(loader)
loader.loader.exec_module(bench)


def executable(path, lines):
    path.write_text("#!/bin/sh\nset -eu\n" + lines, encoding="utf-8")
    path.chmod(0o700)
    return path


class BenchmarkTests(unittest.TestCase):
    def make_inputs(self, root):
        audio = root / "pro sample.wav"
        with wave.open(str(audio), "wb") as file:
            file.setparams((1, 2, 16000, 0, "NONE", "not compressed"))
            file.writeframes(b"\0" * 32000)
        (root / "reference.txt").write_text("Álgebra lineal", encoding="utf-8")
        manifest = root / "manifest.json"
        case = dict(id="sample", language="es", audio=audio.name, reference="reference.txt")
        manifest.write_text(json.dumps([case]), encoding="utf-8")
        return manifest, case

    def test_scoring_unicode_and_error_counts(self):
        self.assertEqual(bench.words("A\u0301LGEBRA, LINEAL."), ["álgebra", "lineal"])
        self.assertEqual(bench.edit_distance(["a", "b"], ["a", "c", "d"]), 2)
        self.assertEqual(bench.edit_distance(["a", "b"], []), 2)

    def test_missing_nano_protocol_is_not_a_pass(self):
        with self.assertRaises(ValueError):
            bench.read_engine("nano", 'some runtime output')

    def test_missing_or_invalid_timing_is_visible(self):
        result = dict(text="álgebra", timing=[dict(start=.6, end=2), dict(start=.1, end=.5)])
        m = bench.calculate("nano", result, 1, ["álgebra"], 2, 100)
        self.assertEqual(m["timestamp_invalid_or_out_of_order"], 2)
        self.assertEqual(m["timestamp_unit"], "word")

    def test_reject_duplicate_fixture_id(self):
        with tempfile.TemporaryDirectory() as temp:
            manifest, case = self.make_inputs(Path(temp))
            manifest.write_text(json.dumps([case, case]), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "repetido"):
                bench.fixture_data(manifest)

    def test_sequential_engine_invocation_and_memories(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            manifest, case = self.make_inputs(root)
            app = executable(root / "Apple Stub", """
test "$1" = --selftest-asr-benchmark
test -f "$2"
test "$3" = es
test "$HF_HUB_OFFLINE" = 1
printf '%s\n' 'ASR_SEGMENT {"text":"álgebra","start":0.0,"end":0.6}'
""")
            mlx = executable(root / "Nano Stub", """
test "$1" = -I
test "$3" = --nano-worker
test -d "$4"
test -f "$5"
test "$6" = es
test "$TRANSFORMERS_OFFLINE" = 1
printf '%s\n' 'ASR_NANO {"text":"álgebra lineal","timing":[{"start":0.0,"end":0.4}],"mlx_peak_allocator_bytes":12345}'
""")
            args = SimpleNamespace(manifest=manifest, app=app, mlx_python=mlx,
                                   model_dir=root, repeats=2, timeout=5)
            first, second = bench.benchmark(args)[0]["runs"]
            self.assertEqual(first["order"], ["apple", "nano"])
            self.assertEqual(second["order"], ["nano", "apple"])
            self.assertEqual(first["apple"]["wer"], .5)
            self.assertEqual(first["nano"]["wer"], 0)
            self.assertIsNone(first["apple"]["mlx_peak_allocator_bytes"])
            self.assertEqual(first["nano"]["mlx_peak_allocator_bytes"], 12345)
            self.assertGreater(first["apple"]["process_peak_rss_bytes"], 0)

    def test_engine_failure_is_not_reported_as_empty_transcript(self):
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaisesRegex(RuntimeError, "código 4"):
                bench.execute(["/bin/sh", "-c", "exit 4"], temp, 5)

    def test_timeout_terminates_process_group(self):
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaisesRegex(RuntimeError, "Tiempo límite"):
                bench.execute(["/bin/sh", "-c", "sleep 20"], temp, .05)


if __name__ == "__main__":
    unittest.main()
