#!/usr/bin/env python3
# Copyright 2026 Simon Annetts/Jak Daniels
# SPDX-License-Identifier: Apache-2.0

"""Renders the speaking bots' voice clips (scripts/loadtest-linux-x64/voices) with Piper.

The load tool joins a bot's greeting clip ("Hello, I am, Bot 3"), and in spatial rooms "at position" and the digits
(and "minus": SpokenPosition.Words), into its line ("Hello, I am, Bot 3 at position three three. two five six. one
zero zero."), so no speech engine is needed where the load tool runs (Linux or
Windows). It trims each clip's silent ends. Re-run this only to change the voices or phrases; the clips are committed.

Needs Piper (pip install piper-tts, in a virtual environment) and the voice models, e.g.:
    python -m piper.download_voices --data-dir ~/piper-voices \\
        en_GB-jenny_dioco-medium en_GB-cori-high en_US-libritts_r-medium
    python scripts/render-voices.py --models ~/piper-voices
and GStreamer's gst-launch-1.0 with opusenc (to encode Ogg Opus).

Only voices whose licences allow distributing generated audio are used: see voices/CREDITS.md.
"""

import argparse
import json
import pathlib
import shutil
import subprocess
import tempfile
import wave

from piper import PiperVoice, SynthesisConfig

# (id, model, LibriTTS-R speaker or None, credit). Order matters: bot N gets voice (N - 1) % len(VOICES).
VOICES = [
    ("jenny", "en_GB-jenny_dioco-medium", None, 'Jenny (Dioco), https://github.com/dioco-group/jenny-tts-dataset'),
    ("cori", "en_GB-cori-high", None, "Cori, Piper voice trained on public-domain LibriVox recordings"),
    ("libritts-0", "en_US-libritts_r-medium", 0, "LibriTTS-R speaker 0 (CC BY 4.0)"),
    ("libritts-40", "en_US-libritts_r-medium", 40, "LibriTTS-R speaker 40 (CC BY 4.0)"),
    ("libritts-120", "en_US-libritts_r-medium", 120, "LibriTTS-R speaker 120 (CC BY 4.0)"),
    ("libritts-300", "en_US-libritts_r-medium", 300, "LibriTTS-R speaker 300 (CC BY 4.0)"),
    ("libritts-550", "en_US-libritts_r-medium", 550, "LibriTTS-R speaker 550 (CC BY 4.0)"),
    ("libritts-850", "en_US-libritts_r-medium", 850, "LibriTTS-R speaker 850 (CC BY 4.0)"),
]

NAMES = 32  # a room holds at most 32 participants

# The number words SpokenPosition.Words uses (clip num-<key>.ogg): coordinates are said digit by digit. A digit
# within a number carries on ("three,"); a number's last digit falls, like the end of a sentence ("three.").
DIGITS = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"]
NUMBER_WORDS = ([(str(n), f"{word},") for n, word in enumerate(DIGITS)]
                + [(f"{n}-end", f"{word}.") for n, word in enumerate(DIGITS)]
                + [("minus", "minus,")])


CREDITS = """# Bot voices: credits and licences

Rendered with [Piper](https://github.com/OHF-Voice/piper1-gpl) by `scripts/render-voices.py`. Piper's own licence
(GPL-3.0) does not cover audio it produces; each voice's training data sets the terms for these clips:

| Folder | Piper voice | Data and licence |
|---|---|---|
| `jenny` | en_GB-jenny_dioco-medium | Voice: **Jenny (Dioco)** ([dataset](https://github.com/dioco-group/jenny-tts-dataset)): commercial use permitted; attribution not required for distributed clips (given here anyway). Fine-tuned from the Hi-Fi TTS reader 92 model (CC BY 4.0). |
| `cori` | en_GB-cori-high | Trained on public-domain [LibriVox](https://librivox.org) recordings. |
| `libritts-*` | en_US-libritts_r-medium, speakers 0, 40, 120, 300, 550, 850 | [LibriTTS-R](http://www.openslr.org/141/) (CC BY 4.0), derived from public-domain LibriVox audiobooks. |

Voices whose data do not allow redistribution were not used (e.g. alan, lessac, ryan, hfc_male/hfc_female).
"""


def greeting_text(number: int) -> str:
    # The comma after "I am" makes a pause before the name.
    return f"Hello, I am, Bot {number}"


def render(voice: PiperVoice, speaker, text: str, out: pathlib.Path, scratch: pathlib.Path) -> None:
    wav_path = scratch / "clip.wav"
    with wave.open(str(wav_path), "wb") as wav:
        voice.synthesize_wav(text, wav, syn_config=SynthesisConfig(speaker_id=speaker))
    # Ogg Opus, mono, 48 kHz: a tenth of the WAV size and decoded by GStreamer everywhere.
    subprocess.run(
        ["gst-launch-1.0", "-q", "filesrc", f"location={wav_path}", "!", "wavparse", "!", "audioconvert", "!",
         "audioresample", "!", "audio/x-raw,rate=48000,channels=1", "!", "opusenc", "bitrate=32000", "!", "oggmux",
         "!", "filesink", f"location={out}"],
        check=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--models", required=True, type=pathlib.Path, help="directory with the Piper .onnx voices")
    parser.add_argument("--out", type=pathlib.Path,
                        default=pathlib.Path(__file__).resolve().parent / "loadtest-linux-x64" / "voices")
    parser.add_argument("--only", choices=["greetings", "numbers"],
                        help="re-render just these clips in the existing set (keeps the rest unchanged in git)")
    args = parser.parse_args()

    if args.only is None:
        if args.out.exists():
            shutil.rmtree(args.out)
        args.out.mkdir(parents=True)
    loaded = {}
    with tempfile.TemporaryDirectory() as scratch_dir:
        scratch = pathlib.Path(scratch_dir)
        for voice_id, model, speaker, _ in VOICES:
            if model not in loaded:
                loaded[model] = PiperVoice.load(args.models / f"{model}.onnx")
            folder = args.out / voice_id
            folder.mkdir(exist_ok=True)
            if args.only in (None, "greetings"):
                for number in range(1, NAMES + 1):
                    render(loaded[model], speaker, greeting_text(number), folder / f"hello-{number:02}.ogg", scratch)
                render(loaded[model], speaker, "at position", folder / "at-position.ogg", scratch)
            if args.only in (None, "numbers"):
                for key, text in NUMBER_WORDS:
                    render(loaded[model], speaker, text, folder / f"num-{key}.ogg", scratch)
            print(f"{voice_id}: {args.only or 'all clips'} rendered")

    manifest = {
        "format": 2,
        "names": NAMES,
        "numbers": [key for key, _ in NUMBER_WORDS],
        "voices": [{"id": v, "model": m, "speaker": s, "credit": c} for v, m, s, c in VOICES],
    }
    (args.out / "voices.json").write_text(json.dumps(manifest, indent=2) + "\n")
    (args.out / "CREDITS.md").write_text(CREDITS)


if __name__ == "__main__":
    main()
