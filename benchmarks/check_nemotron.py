"""Offline Nemotron transcription regressions. Use the pinned nemotron-3.5-ml-560ms
model directory from shared-models/local-models.json and freshly built daemons.

    python3 benchmarks/check_nemotron.py MODEL MANAGED --japanese meeting.wav
    python3 benchmarks/check_nemotron.py MODEL CPP --fleurs DIR --baseline OLD_CPP

Use the 6.7 s Japanese clip from #3183. DIR holds the 20 unpadded English
FLEURS clips from #3205 (16 kHz mono PCM16 .wav and matching UTF-8 .txt).
OLD_CPP is the pre-fix daemon so the padded control gets exactly one lead-in.
"""

import argparse
import json
import subprocess
import tempfile
import unicodedata
import wave
from pathlib import Path

from score_results import normalize, wer


def transcribe(daemon, model, language, paths):
    requests = "".join(json.dumps({"audio_path": str(p)}) + "\n" for p in paths)
    result = subprocess.run(
        [daemon.resolve(), "--model", model, "--engine", "nemotron_ml", "--language", language,
         "--segment-join", "none" if language == "ja" else "space"],
        input=requests + '{"command":"quit"}\n', stdout=subprocess.PIPE,
        encoding="utf-8", check=True, timeout=300,
    )
    ready, *replies = map(json.loads, result.stdout.splitlines())
    if ready.get("status") != "ready" or len(replies) != len(paths):
        raise RuntimeError("Expected ready and one reply per recording")
    return [reply["text"] for reply in replies]


def check_japanese(args):
    text, = transcribe(args.daemon, args.model, "ja", [args.japanese])
    spoken = "".join(c for c in unicodedata.normalize("NFKC", text) if c.isalnum())
    if spoken.replace("3時", "三時") != "明日の会議は午後三時からです資料を準備しておいてください":
        raise SystemExit("Japanese transcript differs from the full reference")


def prepend_silence(path, directory):
    padded = Path(directory) / path.name
    with wave.open(str(path), "rb") as src:
        if src.getparams()[:3] != (1, 2, 16000):
            raise ValueError("Expected 16 kHz mono PCM16")
        with wave.open(str(padded), "wb") as dst:
            dst.setparams(src.getparams())
            dst.writeframes(bytes(32000) + src.readframes(src.getnframes()))
    return padded


def score(label, references, texts):
    errors = words = missed_openings = 0
    for ref, text in zip(references, texts, strict=True):
        hyp = normalize(text)
        _, substitutions, deletions, insertions, count = wer(ref, hyp)
        errors += substitutions + deletions + insertions
        words += count
        missed_openings += ref[:3] != hyp[:3]
    print(f"{label} WER {errors / words:.1%}, first three words wrong on {missed_openings}/20")
    return errors / words, missed_openings


def check_fleurs(args):
    paths = sorted(args.fleurs.glob("*.wav"))
    refs = [normalize(p.with_suffix(".txt").read_text(encoding="utf-8")) for p in paths]
    if len(paths) != 20 or any(len(ref) < 3 for ref in refs):
        raise SystemExit("Expected 20 FLEURS recordings with at least three reference words each")
    with tempfile.TemporaryDirectory() as directory:
        padded = [prepend_silence(p, directory) for p in paths]
        control = transcribe(args.baseline, args.model, "en", padded)
    raw = transcribe(args.daemon, args.model, "en", paths)
    target, openings = score("Padded baseline", refs, control)
    rate, missed = score("Unpadded", refs, raw)
    if rate > target or missed > openings or round(rate * 100, 1) > 7.3:
        raise SystemExit("Unpadded transcription missed the one-second control or 7.3% WER target")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("model", type=Path)
    parser.add_argument("daemon", type=Path)
    clips = parser.add_mutually_exclusive_group(required=True)
    clips.add_argument("--japanese", type=Path)
    clips.add_argument("--fleurs", type=Path)
    parser.add_argument("--baseline", type=Path)
    args = parser.parse_args()
    if args.japanese:
        check_japanese(args)
    elif args.baseline:
        check_fleurs(args)
    else:
        parser.error("--fleurs requires --baseline OLD_CPP")
