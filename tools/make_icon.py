"""앱 아이콘(icon.ico, icon.png)을 그린다. 필요: Pillow.

    python tools/make_icon.py

주황 바탕에 서버(위)에서 장비(아래)로 내려가는 화살표. 16칸 격자에 맞춰 트레이 크기에서도 번지지 않는다.
"""
from pathlib import Path

from PIL import Image, ImageDraw

ORANGE, WHITE = (0xE0, 0x6C, 0x1F, 255), (255, 255, 255, 255)
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]


def draw(size: int) -> Image.Image:
    unit = 64  # 크게 그린 뒤 줄여 가장자리를 부드럽게 한다
    image = Image.new("RGBA", (16 * unit, 16 * unit), (0, 0, 0, 0))
    d = ImageDraw.Draw(image)

    def box(x0, y0, x1, y1, fill, radius=0.0):
        d.rounded_rectangle((x0 * unit, y0 * unit, x1 * unit - 1, y1 * unit - 1), radius * unit, fill)

    box(0, 0, 16, 16, ORANGE, 3.5)
    box(3, 2, 13, 5, WHITE, 1)  # 서버
    box(7, 6, 9, 9, WHITE)  # 화살표 몸통
    d.polygon([(4 * unit, 8 * unit), (12 * unit, 8 * unit), (8 * unit, 11 * unit)], WHITE)
    box(4, 12, 12, 14, WHITE, 0.8)  # 장비
    return image.resize((size, size), Image.Resampling.BOX if size in (16, 32, 64, 128, 256) else Image.Resampling.LANCZOS)


assets = Path(__file__).resolve().parent.parent / "src/SimpleDhcp.App/Assets"
images = [draw(s) for s in SIZES]
images[-1].save(assets / "icon.png")
images[-1].save(assets / "icon.ico", sizes=[(s, s) for s in SIZES], append_images=images[:-1])
print("Saved", assets)
