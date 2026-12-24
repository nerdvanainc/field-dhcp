"""알림 소리(notice.wav)를 만든다. 표준 라이브러리만 쓴다.

    python tools/make_sound.py

부드럽게 올라가는 두 음이며 길이는 0.5초 이하, 최대 음량은 절반 이하다.
"""
import math
import struct
import wave
from pathlib import Path

RATE = 22050
NOTES = (587.33, 880.0)  # D5, A5
NOTE_SECONDS = 0.19
TAIL_SECONDS = 0.04  # 마지막 음이 잘리지 않게 한다
PEAK = 0.3 * 32767


def samples():
    for note in NOTES:
        count = int(RATE * NOTE_SECONDS)
        for i in range(count):
            t = i / RATE
            envelope = min(1.0, t / 0.012) * math.exp(-t * 11) * min(1.0, (count - i) / (RATE * 0.02))
            yield int(math.sin(2 * math.pi * note * t) * envelope * PEAK)
    yield from [0] * int(RATE * TAIL_SECONDS)


path = Path(__file__).resolve().parent.parent / "src/SimpleDhcp.App/Assets/notice.wav"
data = list(samples())
with wave.open(str(path), "wb") as out:
    out.setnchannels(1)
    out.setsampwidth(2)
    out.setframerate(RATE)
    out.writeframes(struct.pack(f"<{len(data)}h", *data))
print(f"Saved {path} ({len(data) / RATE:.2f} s, peak {max(map(abs, data)) / 32767:.0%})")
