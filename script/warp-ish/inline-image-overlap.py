"""Optical checks for adjacent images, text placement and partial SIXEL repaint."""
import base64
import io
import time

from PIL import Image, ImageChops


IMAGE_COLORS = [(245, 23, 135), (9, 227, 104)]
TEXT_COLOR = (224, 181, 52)
REDRAW_CASES = ("sixel-redraw", "sixel-redraw-main")


def message_content():
    parts = []
    images = [("before", (390, 820)), ("between", (1440, 900))]
    for (label, size), color in zip(images, IMAGE_COLORS):
        parts.append({"type": "text", "text": f"PIXEL_GLYPHS {label}"})
        encoded = io.BytesIO()
        Image.new("RGB", size, color).save(encoded, format="PNG")
        parts.append(
            {
                "type": "image",
                "mimeType": "image/png",
                "data": base64.b64encode(encoded.getvalue()).decode(),
            }
        )
    parts.append({"type": "text", "text": "PIXEL_GLYPHS after"})
    return parts


def letter_mask(image, x, top, bottom):
    top = max(top, 0)
    bottom = min(bottom, image.height)
    if bottom <= top:
        return None
    # The same prefix of the adjacent labels appears at this x in all three
    # rows. Restrict it to light neutral ink so colored image pixels cannot pass.
    r, g, b = image.crop((x, top, x + 90, bottom)).split()
    darkest = ImageChops.darker(ImageChops.darker(r, g), b)
    brightest = ImageChops.lighter(ImageChops.lighter(r, g), b)
    light = darkest.point(lambda v: 255 if v > 105 else 0)
    neutral = ImageChops.subtract(brightest, darkest).point(lambda v: 255 if v < 45 else 0)
    return ImageChops.multiply(light, neutral)


def glyph_match(reference, strip):
    if strip is None or strip.height < reference.height:
        return 0
    ink_count = reference.histogram()[255]
    best = 0
    for y in range(strip.height - reference.height + 1):
        candidate = strip.crop((0, y, strip.width, y + reference.height))
        different = ImageChops.difference(reference, candidate).histogram()[255]
        best = max(best, 1 - different / ink_count)
    return best


def measure_text_and_images(image, color_mask):
    boxes = [color_mask(image, c).getbbox() for c in IMAGE_COLORS]
    if any(box is None for box in boxes):
        return {"matches": False, "boxes": boxes}
    first, second = boxes
    x = first[0]
    before = letter_mask(image, x, first[1] - 58, first[1])
    bbox = before.getbbox() if before is not None else None
    if not bbox:
        return {"matches": False, "boxes": boxes, "error": "Reference label above portrait is missing"}
    reference = before.crop((0, bbox[1], before.width, bbox[3]))
    count = reference.histogram()[255]
    gap = second[1] - first[3]
    between = glyph_match(reference, letter_mask(image, x, first[3], second[1]))
    after = glyph_match(reference, letter_mask(image, x, second[3], second[3] + 62))
    return {
        "matches": gap > 0 and count >= 150 and min(between, after) >= 0.94,
        "boxes": boxes,
        "gap_px": gap,
        "reference_text_pixels": count,
        "between_text_match": round(between, 4),
        "after_text_match": round(after, 4),
    }


def emit_redraw(case, scratch, write):
    def stage(name, data):
        write(data)
        (scratch / name).touch()
        deadline = time.monotonic() + 35
        while not (scratch / (name + "-seen")).exists():
            if time.monotonic() >= deadline:
                raise TimeoutError(name)
            time.sleep(0.08)

    anchor = b"\x1b8"
    sixel = b'\x1bP0;0;0q"1;1;204;150#0;2;96;9;53' + b"-".join([b"#0!204~"] * 25) + b"\x1b\\"
    marker = b"\x1b[38;2;224;181;52mPIXEL_CHECK\x1b[0m"
    alt = case == "sixel-redraw"
    if alt:
        write(b"\x1b[?1049h\x1b[2J")
    # Allocate rows before drawing in a normal terminal command block. The
    # seed glyphs make each subsequent EL observable to ConPTY as well.
    write(b"\r\n" * 20 + b"\x1b[16A\x1b[5G\x1b7seed" + anchor + b"\x1b[3Bseed")
    stage("drawn", anchor + sixel + anchor + b"\x1b[3B\x1b[46G" + marker + anchor + b"\x1b[14B" + marker)
    stage("interior", anchor + b"\x1b[3B\x1b[2K" + marker)
    stage("redrawn", anchor + sixel)
    stage("anchor", anchor + b"\x1b[13G\x1b[2K" + anchor + marker)
    if alt:
        write(b"\x1b[?1049l")


def inspect_redraw(case, hwnd, scratch, evidence, await_result, capture, color_mask):
    result = {"case": case, "stages": {}}
    rect = None
    for name in ("drawn", "interior", "redrawn", "anchor"):
        await_result(lambda: (scratch / name).exists(), name, 25)
        # A second frame can lag one terminal event behind the stage marker.
        deadline = time.monotonic() + 3
        while True:
            frame = capture(hwnd)
            raster = color_mask(frame, IMAGE_COLORS[0])
            if name == "drawn":
                rect = raster.getbbox()
            if rect and rect[2] - rect[0] >= 100 and rect[3] - rect[1] >= 70:
                letters = color_mask(frame, TEXT_COLOR)
                inside = letters.crop(rect).histogram()[255]
                outside = letters.histogram()[255] - inside
                filled = raster.crop(rect).histogram()[255]
                area = (rect[2] - rect[0]) * (rect[3] - rect[1])
                if name in ("drawn", "redrawn"):
                    ok = filled >= 0.97 * area and outside >= 200 and inside < 30
                else:
                    # The printed glyphs now occupy a cleared band. Check that
                    # the renderer also kept the unaffected rows of the raster.
                    ok = inside >= 150 and 0.70 * area < filled < 0.96 * area
                measure = {"passes": ok, "raster_rect": rect, "raster_px": filled,
                           "replacement_glyph_px": inside, "outside_glyph_px": outside}
            else:
                measure = {"passes": False, "error": "Initial raster missing", "raster_rect": rect}
            if measure["passes"] or time.monotonic() >= deadline:
                break
            time.sleep(0.12)
        frame.save(evidence / f"{case}-{name}.png")
        result["stages"][name] = measure
        (scratch / (name + "-seen")).touch()
    result["passed"] = all(stage["passes"] for stage in result["stages"].values())
    return result
