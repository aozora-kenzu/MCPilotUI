"""Local asset generator for MCPilotUI:
1. Subsets 4 IoskeleyMono font weights into Assets/Fonts
2. Generates the MCPilotUI GitHub Dark application icon (.png + multi-size .ico)
3. Extracts Tabler outline SVG icons into Styles/Icons.axaml

Usage:
  python scripts/generate_assets.py <font_dir> <tabler_outline_dir>
  or set MCPILOT_FONT_SRC and MCPILOT_TABLER_SRC environment variables.
"""
from __future__ import annotations

import os
import re
import shutil
import sys
import xml.etree.ElementTree as ET

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
APP_DIR = os.path.join(ROOT, "src", "MCPilotUI.App")
FONTS_OUT = os.path.join(APP_DIR, "Assets", "Fonts")
ASSETS_OUT = os.path.join(APP_DIR, "Assets")
ICONS_AXAML_OUT = os.path.join(APP_DIR, "Styles", "Icons.axaml")

DEFAULT_FONT_SRC = os.environ.get("MCPILOT_FONT_SRC", "")
DEFAULT_TABLER_SRC = os.environ.get("MCPILOT_TABLER_SRC", "")

# Daftar ikon Tabler yang dipakai di UI MCPilotUI (key XAML -> nama file SVG Tabler)
TABLER_ICONS = [
    ("IconControl", "layout-dashboard"),
    ("IconSetup", "wand"),
    ("IconTools", "tool"),
    ("IconSettings", "settings"),
    ("IconAbout", "info-circle"),
    ("IconTerminal", "terminal-2"),
    ("IconServer", "server"),
    ("IconCloud", "cloud"),
    ("IconKey", "key"),
    ("IconPlay", "player-play"),
    ("IconStop", "player-stop"),
    ("IconRefresh", "refresh"),
    ("IconCopy", "copy"),
    ("IconExternal", "external-link"),
    ("IconFolder", "folder"),
    ("IconTrash", "trash"),
    ("IconDownload", "download"),
    ("IconCheck", "check"),
    ("IconWarn", "alert-triangle"),
    ("IconClose", "x"),
    ("IconChevronLeft", "chevron-left"),
    ("IconChevronRight", "chevron-right"),
    ("IconChevronUp", "chevron-up"),
    ("IconChevronDown", "chevron-down"),
    ("IconBolt", "bolt"),
    ("IconShield", "shield-lock"),
    ("IconGlobe", "world"),
    ("IconGitHub", "brand-github"),
    ("IconTelegram", "brand-telegram"),
    ("IconPanelBottom", "layout-bottombar"),
    ("IconPlus", "plus"),
]


def subset_fonts(src_dir: str) -> None:
    """Subset 4 weight IoskeleyMono agar ukuran exe tetap ringkas."""
    os.makedirs(FONTS_OUT, exist_ok=True)
    weights = ["Regular", "Medium", "SemiBold", "Bold"]
    unicodes = (
        list(range(0x0020, 0x007F))
        + list(range(0x00A0, 0x0250))
        + list(range(0x2010, 0x2028))
        + [0x2022, 0x2026, 0x20AC, 0x2122, 0x2190, 0x2191, 0x2192, 0x2193]
    )

    try:
        from fontTools import subset
        from fontTools.ttLib import TTFont

        has_ft = True
    except Exception:
        has_ft = False

    for w in weights:
        src = os.path.join(src_dir, f"IoskeleyMono-{w}.ttf")
        dst = os.path.join(FONTS_OUT, f"IoskeleyMono-{w}.ttf")
        if not os.path.exists(src):
            raise FileNotFoundError(f"Font sumber tidak ditemukan: {src}")
        if has_ft:
            opts = subset.Options()
            opts.layout_features = ["kern", "liga", "calt"]
            opts.name_IDs = [1, 2, 3, 4, 6, 16, 17]
            opts.notdef_outline = True
            opts.hinting = False
            opts.drop_tables += ["DSIG"]
            font = TTFont(src)
            sub = subset.Subsetter(opts)
            sub.populate(unicodes=unicodes)
            sub.subset(font)
            font.save(dst)
        else:
            shutil.copy2(src, dst)
        print(f"Font {w}: {os.path.getsize(dst) / 1024:.1f} KB (subset={has_ft})")


def generate_app_icon() -> None:
    """Membuat ikon app MCPilotUI sendiri bergaya GitHub Dark (server + tunnel signal)."""
    from PIL import Image, ImageDraw

    os.makedirs(ASSETS_OUT, exist_ok=True)
    s = 1024
    # Palet GitHub Dark ketat
    bg = (13, 17, 23, 255)        # #0d1117
    surface = (22, 27, 34, 255)   # #161b22
    border = (48, 54, 61, 255)    # #30363d
    blue = (88, 166, 255, 255)    # #58a6ff
    blue2 = (47, 129, 247, 255)   # #2f81f7
    green = (63, 185, 80, 255)    # #3fb950

    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    # Kotak rounded GitHub Dark
    d.rounded_rectangle((28, 28, s - 28, s - 28), radius=220, fill=border)
    d.rounded_rectangle((52, 52, s - 52, s - 52), radius=198, fill=bg)

    # Dua modul server utama (kiri-bawah) ala Tabler Server
    for idx, y in enumerate((390, 620)):
        d.rounded_rectangle((170, y, 780, y + 175), radius=42, fill=surface, outline=border, width=10)
        led = green if idx == 0 else blue
        d.ellipse((230, y + 52, 300, y + 122), fill=led)
        d.rounded_rectangle((350, y + 66, 710, y + 108), radius=20, fill=border)

    # Ikon bolt / tunnel signal di kanan atas (biru GitHub Dark)
    d.ellipse((610, 145, 875, 410), fill=surface, outline=blue2, width=14)
    bolt = [
        (765, 200),
        (685, 290),
        (745, 290),
        (720, 360),
        (805, 265),
        (745, 265),
    ]
    d.polygon(bolt, fill=blue)

    # Garis penghubung sinyal di kiri atas
    d.rounded_rectangle((175, 225, 540, 265), radius=20, fill=blue2)
    d.rounded_rectangle((175, 295, 420, 325), radius=15, fill=border)

    png_path = os.path.join(ASSETS_OUT, "app-icon.png")
    ico_path = os.path.join(ASSETS_OUT, "app-icon.ico")
    img.resize((256, 256), Image.Resampling.LANCZOS).save(png_path)
    sizes = [16, 24, 32, 48, 64, 128, 256]
    frames = [img.resize((sz, sz), Image.Resampling.LANCZOS) for sz in sizes]
    frames[-1].save(ico_path, format="ICO", sizes=[(sz, sz) for sz in sizes], append_images=frames[:-1])
    print(f"Icon saved: {png_path} & {ico_path}")


def svg_to_path_data(svg_file: str) -> str:
    """Konversi semua elemen grafis di file SVG Tabler 24x24 menjadi satu path data Avalonia."""
    tree = ET.parse(svg_file)
    root = tree.getroot()
    parts: list[str] = []

    for elem in root.iter():
        tag = elem.tag.split("}")[-1]
        if tag == "path":
            d = (elem.attrib.get("d") or "").strip()
            # Lewati bounding box kosong bawaan Tabler ("M0 0h24v24H0z")
            if not d or d.replace(" ", "") in ("M00h24v24H0z", "M0,0h24v24H0z"):
                continue
            parts.append(d)
        elif tag == "line":
            x1, y1 = elem.attrib["x1"], elem.attrib["y1"]
            x2, y2 = elem.attrib["x2"], elem.attrib["y2"]
            parts.append(f"M {x1} {y1} L {x2} {y2}")
        elif tag == "circle":
            cx = float(elem.attrib["cx"])
            cy = float(elem.attrib["cy"])
            r = float(elem.attrib["r"])
            parts.append(
                f"M {cx - r:g} {cy:g} A {r:g} {r:g} 0 1 0 {cx + r:g} {cy:g} "
                f"A {r:g} {r:g} 0 1 0 {cx - r:g} {cy:g}"
            )
        elif tag == "rect":
            x = float(elem.attrib.get("x", "0"))
            y = float(elem.attrib.get("y", "0"))
            w = float(elem.attrib["width"])
            h = float(elem.attrib["height"])
            rx = float(elem.attrib.get("rx", "0"))
            if rx > 0:
                rx = min(rx, w / 2, h / 2)
                parts.append(
                    f"M {x + rx:g} {y:g} H {x + w - rx:g} "
                    f"A {rx:g} {rx:g} 0 0 1 {x + w:g} {y + rx:g} "
                    f"V {y + h - rx:g} "
                    f"A {rx:g} {rx:g} 0 0 1 {x + w - rx:g} {y + h:g} "
                    f"H {x + rx:g} "
                    f"A {rx:g} {rx:g} 0 0 1 {x:g} {y + h - rx:g} "
                    f"V {y + rx:g} "
                    f"A {rx:g} {rx:g} 0 0 1 {x + rx:g} {y:g} Z"
                )
            else:
                parts.append(f"M {x:g} {y:g} H {x + w:g} V {y + h:g} H {x:g} Z")
        elif tag in ("polyline", "polygon"):
            pts = re.findall(r"-?\d*\.?\d+", elem.attrib.get("points", ""))
            if len(pts) >= 4:
                seg = [f"M {pts[0]} {pts[1]}"]
                for i in range(2, len(pts), 2):
                    seg.append(f"L {pts[i]} {pts[i + 1]}")
                if tag == "polygon":
                    seg.append("Z")
                parts.append(" ".join(seg))

    return " ".join(parts)


def generate_icons_axaml(tabler_dir: str) -> None:
    """Bangun Styles/Icons.axaml langsung dari file SVG Tabler lokal."""
    os.makedirs(os.path.dirname(ICONS_AXAML_OUT), exist_ok=True)
    lines = [
        '<ResourceDictionary xmlns="https://github.com/avaloniaui"',
        '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
        "  <!-- Tabler outline icons (24x24) -->",
    ]
    for key, name in TABLER_ICONS:
        svg_path = os.path.join(tabler_dir, f"{name}.svg")
        if not os.path.exists(svg_path):
            raise FileNotFoundError(f"Ikon Tabler tidak ditemukan: {svg_path}")
        data = svg_to_path_data(svg_path)
        lines.append(f'  <StreamGeometry x:Key="{key}">{data}</StreamGeometry>')

    lines.extend([
        "",
        "  <!-- Tombol kontrol window frameless (kotak 10x10) -->",
        '  <StreamGeometry x:Key="WinMinimize">M0.5,5 H9.5</StreamGeometry>',
        '  <StreamGeometry x:Key="WinMaximize">M0.5,0.5 H9.5 V9.5 H0.5 Z</StreamGeometry>',
        '  <StreamGeometry x:Key="WinRestore">M2.5,2.5 V0.5 H9.5 V7.5 H7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z</StreamGeometry>',
        '  <StreamGeometry x:Key="WinClose">M0.5,0.5 L9.5,9.5 M9.5,0.5 L0.5,9.5</StreamGeometry>',
        "</ResourceDictionary>",
        "",
    ])
    with open(ICONS_AXAML_OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))
    print(f"Icons.axaml generated ({len(TABLER_ICONS)} Tabler icons)")


def main() -> None:
    font_dir = sys.argv[1] if len(sys.argv) > 1 else DEFAULT_FONT_SRC
    tabler_dir = sys.argv[2] if len(sys.argv) > 2 else DEFAULT_TABLER_SRC
    if not font_dir or not tabler_dir:
        raise SystemExit(
            "Usage: python scripts/generate_assets.py <font_dir> <tabler_outline_dir> "
            "(or set MCPILOT_FONT_SRC and MCPILOT_TABLER_SRC)."
        )
    subset_fonts(font_dir)
    try:
        generate_app_icon()
    except ModuleNotFoundError:
        print("Pillow tidak tersedia; gunakan scripts/generate_icon.ps1 untuk membuat app-icon.png & app-icon.ico.")
    generate_icons_axaml(tabler_dir)
    print("ASSETS STEP COMPLETE")


if __name__ == "__main__":
    main()
