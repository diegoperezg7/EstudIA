#!/usr/bin/env python3
"""Opt-in local SpeechAnalyzer vs Cohere Nano experiment; does not install anything."""
import argparse
import importlib.metadata
import inspect
import json
import math
import os
from pathlib import Path
import platform
import re
import signal
import subprocess
import sys
import tempfile
import time
import unicodedata
import wave



def words(text):
    return re.findall(r"[^\W_]+", unicodedata.normalize("NFC", text).casefold())


def edit_distance(a, b):
    """Levenshtein word errors (substitution, insertion, deletion), linear memory."""
    if len(a) < len(b):
        a, b = b, a
    row = list(range(len(b) + 1))
    for i, x in enumerate(a, 1):
        next_row = [i]
        for j, y in enumerate(b, 1):
            next_row.append(min(row[j] + 1, next_row[-1] + 1, row[j - 1] + (x != y)))
        row = next_row
    return row[-1]


def fixture_data(manifest):
    document = json.loads(manifest.read_text(encoding="utf-8"))
    if not isinstance(document, list) or not document:
        raise ValueError("El manifiesto debe ser una lista no vacía.")
    cases, ids = [], set()
    for entry in document:
        ident = entry["id"]
        if not isinstance(ident, str) or not re.fullmatch(r"[a-zA-Z0-9_-]{1,60}", ident) or ident in ids:
            raise ValueError("Identificador de muestra no válido o repetido.")
        ids.add(ident)
        language = entry["language"]
        if language not in {"es", "en"}:
            raise ValueError(f"{ident}: usa un idioma es o en.")
        audio = (manifest.parent / entry["audio"]).resolve(strict=True)
        reference = (manifest.parent / entry["reference"]).resolve(strict=True)
        if not audio.is_file() or not reference.is_file():
            raise ValueError(f"{ident}: usa archivos normales de audio y referencia.")
        with wave.open(str(audio), "rb") as wav:
            if (wav.getnchannels(), wav.getsampwidth(), wav.getframerate()) != (1, 2, 16000):
                raise ValueError(f"{ident}: WAV PCM mono 16 kHz, 16 bits requerido.")
            duration = wav.getnframes() / wav.getframerate()
        if not 0 < duration <= 3600:
            raise ValueError(f"{ident}: duración admitida entre 0 y 3.600 segundos.")
        expected = words(reference.read_text(encoding="utf-8"))
        if not 0 < len(expected) <= 15000:
            raise ValueError(f"{ident}: la referencia tiene que incluir 1–15000 palabras.")
        cases.append((ident, audio, language, duration, expected))
    return cases


def execute(command, cwd, timeout):
    """Measure a fresh process, not the cumulative maximum of all children."""
    env = {k: os.environ[k] for k in ("PATH", "HOME", "LANG", "LC_CTYPE", "TMPDIR")
           if k in os.environ}
    env.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", HF_HUB_DISABLE_TELEMETRY="1")
    with tempfile.TemporaryFile() as output:
        start = time.monotonic()
        child = subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                                 stdout=output, stderr=subprocess.DEVNULL, start_new_session=True)
        try:
            while True:
                pid, status, usage = os.wait4(child.pid, os.WNOHANG)
                if pid:
                    break
                if time.monotonic() - start > timeout:
                    raise RuntimeError("Tiempo límite de la transcripción superado.")
                time.sleep(0.01)
        except BaseException:
            try:
                os.killpg(child.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            child.wait()
            raise
        child.returncode = os.waitstatus_to_exitcode(status)
        elapsed = time.monotonic() - start
        if child.returncode != 0:
            raise RuntimeError(f"El motor terminó con código {child.returncode}; ejecuta su self-test individual para diagnosticar.")
        if output.seek(0, os.SEEK_END) > 16 * 1024 ** 2:
            raise RuntimeError("La salida superó el límite de este benchmark.")
        output.seek(0)
        peak_bytes = usage.ru_maxrss * (1 if sys.platform == "darwin" else 1024)
        return output.read().decode("utf-8"), elapsed, peak_bytes


def nano_worker(model_path, audio, language):
    # Imports are private to the child. No Python/MLX dependency in the app.
    import mlx.core as mx
    from mlx_audio.stt import load

    model = load(str(model_path))
    needed = {"language", "transcript_mode", "word_timestamps"}
    if not needed <= set(inspect.signature(model.generate).parameters):
        raise RuntimeError("Esta instalación de mlx-audio no admite Cohere Transcribe 2 Nano.")
    result = model.generate(str(audio), language=language, transcript_mode="verbatim",
                            word_timestamps=True)
    timing = [dict(start=word["start"], end=word["end"])
              for segment in result.segments for word in segment.get("words", ())]
    peak = getattr(mx, "get_peak_memory", None)
    print("ASR_NANO " + json.dumps(dict(
        text=result.text, timing=timing, mlx_peak_allocator_bytes=peak() if peak else None,
        mlx_audio_version=importlib.metadata.version("mlx-audio"),
        mlx_version=importlib.metadata.version("mlx"),
    ), ensure_ascii=False, allow_nan=False))


def read_engine(name, output):
    if name == "apple":
        segments = [json.loads(line[len("ASR_SEGMENT "):]) for line in output.splitlines()
                    if line.startswith("ASR_SEGMENT ")]
        return dict(text=" ".join(segment["text"] for segment in segments), timing=segments)
    records = [line[len("ASR_NANO "):] for line in output.splitlines()
               if line.startswith("ASR_NANO ")]
    if len(records) != 1:
        raise ValueError("Falta la salida JSON de Nano; no se puede comparar la ejecución.")
    return json.loads(records[0])


def calculate(name, result, duration, expected, elapsed, rss):
    recognized = words(result["text"])
    if len(recognized) > 15000:
        raise ValueError("La salida tiene más de 15000 palabras.")
    errors = edit_distance(expected, recognized)
    timings, previous, invalid = result["timing"], -1.0, 0
    for span in timings:
        start, end = span["start"], span["end"]
        if (not math.isfinite(start) or not math.isfinite(end) or
                not 0 <= start <= end <= duration + 0.1 or start + 0.001 < previous):
            invalid += 1
        previous = start
    return dict(word_errors=errors, reference_words=len(expected), recognized_words=len(recognized),
                wer=round(errors / len(expected), 5), wall_seconds=round(elapsed, 4),
                real_time_factor=round(elapsed / duration, 5), process_peak_rss_bytes=rss,
                mlx_peak_allocator_bytes=result.get("mlx_peak_allocator_bytes"),
                mlx_audio_version=result.get("mlx_audio_version"), mlx_version=result.get("mlx_version"),
                timestamp_unit="segment" if name == "apple" else "word",
                timestamp_count=len(timings), timestamp_invalid_or_out_of_order=invalid)


def benchmark(args):
    with tempfile.TemporaryDirectory(prefix="estudia-asr-") as work:
        result = []
        script = str(Path(__file__).resolve())
        for ident, audio, language, duration, expected in fixture_data(args.manifest):
            engines = {
                "apple": [str(args.app), "--selftest-asr-benchmark", str(audio), language],
                "nano": [str(args.mlx_python), "-I", script, "--nano-worker",
                         str(args.model_dir), str(audio), language],
            }
            cases = []
            for run in range(args.repeats):
                order = ("apple", "nano") if run % 2 == 0 else ("nano", "apple")
                metrics = {}
                for name in order:
                    try:
                        output, elapsed, rss = execute(engines[name], work, args.timeout)
                        metrics[name] = calculate(name, read_engine(name, output),
                                                  duration, expected, elapsed, rss)
                    except (OSError, ValueError, RuntimeError) as error:
                        raise RuntimeError(f"{ident} · {name}: {error}") from None
                cases.append(dict(order=list(order), **metrics))
            result.append(dict(id=ident, language=language, duration_seconds=round(duration, 3), runs=cases))
        return result


def main():
    if len(sys.argv) == 5 and sys.argv[1] == "--nano-worker":
        os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", HF_HUB_DISABLE_TELEMETRY="1")
        model_path = Path(sys.argv[2]).resolve(strict=True)
        if not model_path.is_dir() or not (model_path / "config.json").is_file():
            raise SystemExit("Carpeta local del modelo requerida.")
        nano_worker(model_path, Path(sys.argv[3]).resolve(strict=True), sys.argv[4])
        return
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("app", "mlx-python", "model-dir", "manifest", "report"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--repeats", type=int, choices=range(1, 6), default=2)
    parser.add_argument("--timeout", type=int, choices=range(10, 3601), metavar="SECONDS", default=600)
    args = parser.parse_args()
    if sys.platform != "darwin" or platform.machine() != "arm64":
        parser.error("El benchmark real requiere macOS Apple Silicon.")
    try:
        # Keep the absolute executable path spelling, including the final symlink: Python venv
        # activation depends on the interpreter path (resolving it selects the wrong Python).
        for name in ("app", "mlx_python", "model_dir", "manifest"):
            setattr(args, name, getattr(args, name).expanduser().absolute())
        for name in ("app", "mlx_python", "manifest"):
            if not getattr(args, name).is_file():
                raise ValueError(f"Archivo local obligatorio: {name}.")
        if not args.model_dir.is_dir() or not (args.model_dir / "config.json").is_file():
            raise ValueError("Indica una carpeta local de los pesos de Nano con config.json.")
        if args.report.exists():
            raise ValueError("El informe ya existe; indica otra ruta.")
        memory = int(subprocess.check_output(["/usr/sbin/sysctl", "-n", "hw.memsize"], text=True).strip())
        model = subprocess.check_output(["/usr/sbin/sysctl", "-n", "hw.model"], text=True).strip()
        report = dict(schema_version=1, host_model=model, host_unified_memory_bytes=memory,
                      macos=platform.mac_ver()[0], model_local_directory_name=args.model_dir.name,
                      fixtures=benchmark(args))
        with args.report.open("x", encoding="utf-8") as file:
            json.dump(report, file, ensure_ascii=False, allow_nan=False, indent=2)
            file.write("\n")
    except (OSError, ValueError, KeyError, TypeError, RuntimeError, wave.Error, subprocess.SubprocessError) as error:
        parser.exit(1, f"Error: {error}\n")


if __name__ == "__main__":
    main()
