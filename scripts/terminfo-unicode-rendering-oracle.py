"""Generate the independent Menlo outline and Apple Color Emoji bitmap references."""

import argparse
from hashlib import sha256
from io import BytesIO
import json
from pathlib import Path

from fontTools import __version__ as fonttools_version
from fontTools.pens.pointInsidePen import PointInsidePen
from fontTools.ttLib import TTFont
from PIL import Image, __version__ as pillow_version
import uharfbuzz as hb


SYSTEM_FONTS = Path("/System/Library/Fonts")
SIZE = 26
TILES = 12
BOX = {"width": 16, "height": 28, "yFromBaseline": -23}
TABLES = ("name", "cmap", "glyf", "GSUB", "morx")
PRIMARY = ("Menlo", "f2d400484a6aace67980730ec0a9ef24ce9e535a2604f118e6fdc2510021b85f")
FALLBACK = ("Apple Color Emoji", "12bc8221a908c5bcf05f0fce940d3c3f6e9d09d8d806ffe31a969b4ac9be8f9e")
TEXT = ("e", "e\u0301")
JOINED = "\U0001f468\u200d\U0001f469\u200d\U0001f467"
UNJOINED = JOINED.split("\u200d")


def digest(data):
    return sha256(data).hexdigest()


def load(pin):
    name, expected = pin
    path = SYSTEM_FONTS / (name + ".ttc")
    data = path.read_bytes()
    if digest(data) != expected:
        raise ValueError(f"Pinned collection bytes changed for {name}")
    return hb.Font(hb.Face(data, 0)), TTFont(path, fontNumber=0)


def identity(font, pin):
    name = font["name"]
    return {
        "collectionSha256": pin[1], "index": 0,
        "family": name.getDebugName(1), "style": name.getDebugName(2),
        "version": name.getDebugName(5), "postscript": name.getDebugName(6),
        "tables": {tag: digest(font.reader[tag]) for tag in TABLES if tag in font},
    }


def shape(font, text):
    buffer = hb.Buffer()
    buffer.add_str(text)
    buffer.guess_segment_properties()
    hb.shape(font, buffer)
    return [{"id": g.codepoint, "cluster": g.cluster, "advance": p.x_advance,
             "xOffset": p.x_offset, "yOffset": p.y_offset}
            for g, p in zip(buffer.glyph_infos, buffer.glyph_positions)]


def outline(table, glyph, upem, box=BOX):
    glyphs = table.getGlyphSet()
    name = table.getGlyphName(glyph["id"])

    def inside(x, y):
        pen = PointInsidePen(glyphs, (x * upem / SIZE, -y * upem / SIZE))
        glyphs[name].draw(pen)
        return pen.getResult()

    top = box["yFromBaseline"]
    return ["".join(str(sum(inside(x + dx, y + dy)
                            for dx in (0.25, 0.75) for dy in (0.25, 0.75)))
                    for x in range(box["width"])) for y in range(top, top + box["height"])]


def bitmap(table, glyph):
    entry = table["sbix"].strikes[SIZE].glyphs[table.getGlyphName(glyph["id"])]
    if entry.graphicType.strip() != "png":
        raise ValueError("Missing color bitmap")
    image = Image.open(BytesIO(entry.imageData)).convert("RGBA")
    bounds = image.getbbox()
    if bounds is None:
        raise ValueError("Blank color bitmap")
    signature = image.crop(bounds).convert("RGBa").resize((TILES, TILES), Image.Resampling.BOX)
    return {"pngSha256": digest(entry.imageData), "bounds": bounds, "tiles": signature.tobytes().hex()}


def verify_shaping(primary_text, primary_emoji, joined, unjoined, singles):
    if [g["id"] for g in primary_text] != [72, 171] or any(g["advance"] != 1233 for g in primary_text):
        raise ValueError("Menlo control and accent did not produce their expected glyphs")
    if any(glyphs[0]["id"] != 0 for glyphs in primary_emoji):
        raise ValueError("Menlo unexpectedly covers an emoji component")
    if [g["id"] for g in joined] != [1544] or [g["id"] for g in unjoined] != [1193, 1366, 1187] or unjoined != singles:
        raise ValueError("Apple Color Emoji did not shape the exact family and independent controls")


def report():
    primary, primary_table = load(PRIMARY)
    fallback, fallback_table = load(FALLBACK)
    with primary_table, fallback_table:
        primary_text = [shape(primary, text)[0] for text in TEXT]
        primary_emoji = [shape(primary, text) for text in UNJOINED]
        joined, unjoined = [shape(fallback, text) for text in (JOINED, "".join(UNJOINED))]
        # Solo controls have cluster zero. The contiguous unjoined run has clusters 0, 1, 2.
        singles = [shape(fallback, text)[0] | {"cluster": i} for i, text in enumerate(UNJOINED)]
        verify_shaping(primary_text, primary_emoji, joined, unjoined, singles)
        return {
            "schemaVersion": 1, "sizeDip": SIZE, "tileSide": TILES, "outlineBox": BOX,
            "tools": {"harfbuzz": hb.version_string(), "uharfbuzz": hb.__version__,
                      "fonttools": fonttools_version, "pillow": pillow_version},
            "primary": identity(primary_table, PRIMARY), "fallback": identity(fallback_table, FALLBACK),
            "text": [{"text": text, "glyph": glyph, "mask": outline(primary_table, glyph, primary.face.upem)}
                     for text, glyph in zip(TEXT, primary_text)],
            "primaryEmoji": primary_emoji,
            "joined": {"text": JOINED, "glyph": joined[0], "bitmap": bitmap(fallback_table, joined[0])},
            "unjoined": [{"text": text, "glyph": glyph, "bitmap": bitmap(fallback_table, glyph)}
                         for text, glyph in zip(UNJOINED, unjoined)],
        }


def record_presentation_shapes(specimens, face, font, expected_glyphs):
    for specimen, expected in zip(specimens.values(), expected_glyphs, strict=True):
        glyphs = shape(font, specimen["text"])
        if [glyph["id"] for glyph in glyphs] != expected or any(
            g["advance"] or g["xOffset"] or g["yOffset"] for g in glyphs[1:] if g["id"] == 3
        ):
            raise ValueError(f"Unexpected shaping for {face} {specimen['text']}")
        specimen[face] = glyphs


def record_presentation_reference(specimen, face, font, table):
    glyph = specimen[face][0]
    if face == "primary" or specimen["text"] in ("🇺", "🇸"):
        name = table.getGlyphName(glyph["id"])
        if "sbix" in table and any(strike.glyphs[name].graphicType for strike in table["sbix"].strikes.values()):
            raise ValueError(f"Expected an outline for {specimen['text']}")
        box = BOX if face == "primary" else {**BOX, "width": 32}
        specimen[face + "Outline"] = {"box": box, "mask": outline(table, glyph, font.face.upem, box)}
    else:
        specimen["fallbackBitmap"] = bitmap(table, glyph)


def emoji_presentation_report():
    specimens = {
        "us": "🇺🇸", "canada": "🇨🇦", "indicatorU": "🇺", "indicatorS": "🇸",
        "bare": "☺", "vs15": "☺\ufe0e", "vs16": "☺\ufe0f", "party": "🎉",
    }
    glyph_ids = {
        "primary": [[0, 0], [0, 0], [0], [0], [2542], [2542, 3], [2542, 3], [0]],
        "fallback": [[608], [413], [36], [34], [214], [214, 3], [214, 3], [783]],
    }
    reference_keys = {
        "primary": ("bare", "vs15", "vs16"),
        "fallback": ("indicatorU", "indicatorS", "vs16", "us", "canada", "party"),
    }
    results = {"schemaVersion": 1, "sizeDip": SIZE, "tileSide": TILES,
               "tools": {"harfbuzz": hb.version_string(), "uharfbuzz": hb.__version__,
                         "fonttools": fonttools_version, "pillow": pillow_version},
               "specimens": {key: {"text": text} for key, text in specimens.items()}}
    for face, pin in (("primary", PRIMARY), ("fallback", FALLBACK)):
        font, table = load(pin)
        with table:
            results[face] = identity(table, pin)
            record_presentation_shapes(results["specimens"], face, font, glyph_ids[face])
            for key in reference_keys[face]:
                record_presentation_reference(results["specimens"][key], face, font, table)
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--emoji-presentation", action="store_true")
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    expected = json.dumps(emoji_presentation_report() if args.emoji_presentation else report(), indent=2) + "\n"
    if args.check:
        if args.output.read_text(encoding="utf-8") != expected:
            parser.error("Retained font reference differs")
    else:
        args.output.write_text(expected, encoding="utf-8")


if __name__ == "__main__":
    main()
