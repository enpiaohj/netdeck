"""把 render-appicon.ps1 渲染出的各尺寸 PNG 打包为 NetDeck.ico 与 NetDeck-icon-1024.png。
用法（仅 Windows，依赖 PowerShell 7 与 Pillow，只在开发期使用）：
  pwsh -NoProfile -STA -File scripts/appicon/render-appicon.ps1 -OutDir <帧目录>
  python scripts/appicon/build-appicon.py <帧目录>
每个尺寸用各自渲染的帧（16-32 px 为简化字形），不从大图缩放。
"""
import sys
from pathlib import Path

from PIL import Image

frames = Path(sys.argv[1])
assets = Path(__file__).resolve().parents[2] / "src" / "NetDeck.Desktop" / "Assets"
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
win = {n: Image.open(frames / f"win-{n}.png").convert("RGBA") for n in sizes}
win[256].save(assets / "NetDeck.ico", format="ICO", sizes=[(n, n) for n in sizes],
              append_images=[win[n] for n in sizes if n != 256])
win[256].save(assets / "NetDeck-icon-256.png")  # 界面左侧导航的品牌图标
Image.open(frames / "mac-1024.png").convert("RGBA").save(assets / "NetDeck-icon-1024.png")
for n, im in win.items():
    assert im.size == (n, n) and im.getextrema()[3][1] > 0, n
print("ok", assets)
