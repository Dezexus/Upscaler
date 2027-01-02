import json
import subprocess
import sys

import numpy as np
import pytest
from PIL import Image

from test_core import FakeUpscaler, noise
from upscaler import core, erase


def red(rgb, mask):
    """Вместо модели: закрашивает дыру красным."""
    assert rgb.shape[:2] == mask.shape and not mask.all()
    return np.where(mask[..., None], np.uint8([255, 0, 0]), rgb)


class FakeEraser:
    run = staticmethod(red)

    def load(self):
        pass


def test_stroke():
    mask = erase.draw_stroke(100, 60, [(20, 30), (70, 30)], 5)
    assert mask.shape == (60, 100)
    assert mask[30, 15:76].all() and not mask[30, :14].any() and not mask[30, 77:].any()
    assert 10 <= mask[:, 45].sum() <= 12
    assert erase.draw_stroke(100, 60, [(20, 30)], 5).any()
    assert not erase.draw_stroke(100, 60, [(-50, 30)], 5).any()


@pytest.mark.parametrize("shape,stroke,radius", [
    ((300, 400), [(200, 150)], 20),                      # меньше окна модели
    ((1000, 3000), [(10, 500), (2990, 480)], 6),         # провод через всю картинку
    ((2000, 2500), [(900, 900), (1500, 1100)], 400),     # крупный объект, считается уменьшенным
    ((20, 30), [(5, 5)], 3),
])
def test_only_mask_changes(shape, stroke, radius):
    rgb = noise(*shape)
    mask = erase.draw_stroke(shape[1], shape[0], stroke, radius)
    windows = []

    def run(part, hole):
        windows.append(max(hole.shape))
        return red(part, hole)

    part, x, y = erase.erase(rgb, mask, run)
    out = rgb.copy()
    out[y:y + part.shape[0], x:x + part.shape[1]] = part
    assert np.array_equal(out[~mask], rgb[~mask])
    # у крупного объекта край плавно сходится с фоном, поэтому проверяется середина
    inner = erase.draw_stroke(shape[1], shape[0], stroke, radius - 30) if radius > 100 else mask
    assert np.abs(out[inner].astype(int) - [255, 0, 0]).max() <= 1
    assert max(windows) <= erase.CELL + 2 * erase.MARGIN


def test_whole_picture_is_error():
    with pytest.raises(core.UpscaleError, match="вся картинка"):
        erase.erase(noise(50, 50), np.ones((50, 50), bool), red)


@pytest.mark.parametrize("mode", ["RGB", "L", "RGBA"])
def test_edits_in_result(tmp_path, mode):
    im = Image.new(mode, (100, 80), {"RGB": (0, 0, 255), "L": 0, "RGBA": (0, 0, 255, 128)}[mode])
    src = tmp_path / "a.png"
    im.save(src)
    before = src.read_bytes()
    edits = []
    for i, point in enumerate([(20, 20), (70, 50)]):
        x, y, *_ = erase.process_erase(src, FakeEraser(), [{"points": [point], "radius": 6}], tmp_path / f"e{i}.png", edits)
        edits.append({"file": str(tmp_path / f"e{i}.png"), "x": x, "y": y})
    def pixels(**k):
        with Image.open(core.process_file(src, FakeUpscaler(), "art", "2x", "png", **k)) as out:
            assert out.mode == mode
            return [out.getpixel((x * 2, y * 2)) for x, y in ((20, 20), (70, 50), (45, 70))]
    clean, one, both = pixels(), pixels(edits=edits[:1]), pixels(edits=edits)
    assert clean[0] == clean[1] == clean[2] == both[2]
    assert one[0] != clean[0] and one[1] == clean[1] and both[0] == one[0] and both[1] != clean[1]
    core.process_preview(src, FakeUpscaler(), "art", "2x", (0, 0, 100, 80), tmp_path / "p.png", edits=edits)
    with Image.open(tmp_path / "p.png") as p:
        assert p.getpixel((40, 40)) == both[0]
    assert src.read_bytes() == before


def test_several_strokes(tmp_path):
    Image.new("RGB", (100, 80), "blue").save(tmp_path / "a.png")
    strokes = [{"points": [(20, 20)], "radius": 5}, {"points": [(70, 50)], "radius": 8}]
    x, y, w, h = erase.process_erase(tmp_path / "a.png", FakeEraser(), strokes, tmp_path / "e.png")
    assert (x, y, x + w, y + h) == (15, 15, 79, 59)
    with Image.open(tmp_path / "e.png") as im:
        assert [im.getpixel((px - x, py - y)) for px, py in ((20, 20), (70, 50), (45, 35))] == [(255, 0, 0), (255, 0, 0), (0, 0, 255)]


def letters():
    """Белая надпись с серым сглаженным краем; ещё одна белая точка вне области."""
    rgb = np.full((100, 200, 3), 40, np.uint8)
    rgb[39:61, 49:91] = 130
    rgb[40:60, 50:90] = 250
    rgb[10, 180] = 255
    return core.Picture(rgb, None, False, None)


BOX = [(30, 20), (150, 20), (150, 80), (30, 80)]


@pytest.mark.parametrize("grow,box", [(0, (40, 60, 50, 90)), (1, (39, 61, 49, 91)), (5, (35, 65, 45, 95))])
def test_area_by_color(grow, box):
    mask, x, y = erase.select_area(letters(), BOX, [255, 255, 255], 20, grow)
    full = np.zeros((100, 200), bool)
    full[y:y + mask.shape[0], x:x + mask.shape[1]] = mask
    expected = np.zeros_like(full)
    expected[box[0]:box[1], box[2]:box[3]] = True
    assert np.array_equal(full, expected)


def test_area_shape_and_limits():
    pic = letters()
    mask, x, y = erase.select_area(pic, [(20, 10), (60, 10), (20, 50)])  # треугольник целиком
    assert mask[15 - y, 25 - x] and not mask[45 - y, 55 - x]
    assert not erase.select_area(pic, BOX, [255, 0, 0], 10, 5)[0].any()
    assert erase.select_area(pic, [(300, 10), (400, 10), (300, 50)]) is None
    edge, _, _ = erase.select_area(pic, [(-50, -50), (400, -50), (400, 300), (-50, 300)], [255, 255, 255], 10, 8)
    assert edge.shape == (100, 200) and edge[2:19, 172:189].all() and not edge[:, 189:].any()
    pic.alpha = np.zeros((100, 200), np.uint8)
    assert not erase.select_area(pic, BOX, [255, 255, 255], 20, 2)[0].any()


def test_pick_color():
    assert erase.pick_color(letters(), 70.4, 50.9) == [250] * 3
    assert erase.pick_color(letters(), -5, 500) == [40] * 3


def test_area_preview_and_erase(tmp_path):
    pic = letters()
    Image.fromarray(pic.rgb).save(tmp_path / "a.png")
    area = {"points": BOX, "color": [255, 255, 255], "tolerance": 20, "grow": 1}
    x, y, w, h, found = erase.preview_area(pic, tmp_path / "m.png", **area)
    with Image.open(tmp_path / "m.png") as m:
        assert found and m.size == (w, h) and m.getpixel((70 - x, 50 - y))[3] == 255 and m.getpixel((40 - x, 30 - y))[3] == 0
    assert erase.preview_area(pic, tmp_path / "n.png", **{**area, "color": [0, 255, 0]})[4] is False
    x, y, w, h = erase.process_erase(tmp_path / "a.png", FakeEraser(), [], tmp_path / "e.png", areas=[area])
    assert (x, y, w, h) == (49, 39, 42, 22)


class NoUpscaler:
    """Без обработки нейросеть не нужна: любое обращение к ней - ошибка."""


@pytest.mark.parametrize("mode", ["RGB", "L", "RGBA"])
def test_save_without_upscale(tmp_path, mode):
    im = Image.fromarray(noise(60, 90, 4)).convert(mode)
    if mode == "RGBA":
        im.putalpha(Image.fromarray(np.maximum(np.asarray(im)[..., 3], 1)))
    im.save(tmp_path / "a.png")
    out = core.process_file(tmp_path / "a.png", NoUpscaler(), "", "edit", "png", suffix="_{size}_{model}")
    assert out.name == "a_edit.png"
    with Image.open(out) as same:
        assert same.mode == mode and np.array_equal(np.asarray(same), np.asarray(im))
    x, y, *_ = erase.process_erase(tmp_path / "a.png", FakeEraser(), [{"points": [(40, 30)], "radius": 5}], tmp_path / "e.png")
    edits = [{"file": str(tmp_path / "e.png"), "x": x, "y": y}]
    with Image.open(core.process_file(tmp_path / "a.png", NoUpscaler(), "", "edit", "png", edits=edits)) as changed:
        diff = (np.asarray(changed) != np.asarray(im)).reshape(60, 90, -1).any(-1)
    mask = erase.draw_stroke(90, 60, [(40, 30)], 5)
    assert diff[mask].mean() > 0.9 and not diff[~mask].any()


def test_lost_edit(tmp_path):
    Image.new("RGB", (20, 20)).save(tmp_path / "a.png")
    with pytest.raises(core.UpscaleError, match="закрасьте"):
        core.load_image(tmp_path / "a.png", edits=[{"file": str(tmp_path / "no.png"), "x": 0, "y": 0}])


def test_not_listed_as_upscaler(tmp_path, monkeypatch):
    monkeypatch.setattr(core, "MODELS_DIR", tmp_path)
    (tmp_path / core.ERASE_MODEL).write_bytes(b"1")
    assert core.list_models() == []


def test_out_of_memory_uses_cpu(monkeypatch):
    class OutOfMemoryError(RuntimeError):
        pass

    class Model:
        def to(self, device):
            pass

    devices = []

    def run(self, rgb, mask, device):
        devices.append(device)
        if device == "cuda":
            raise OutOfMemoryError
        return np.ones(rgb.shape, np.float32)

    monkeypatch.setattr(erase.Eraser, "_run", run)
    eraser = erase.Eraser("cuda")
    eraser.model = Model()
    mask = erase.draw_stroke(64, 64, [(30, 30)], 5)
    assert (eraser.run(noise(64, 64), mask)[mask] == 255).all() and devices == ["cuda", "cpu"]


needs_model = pytest.mark.skipif(not (core.MODELS_DIR / core.ERASE_MODEL).exists(), reason="нет модели LaMa")


@needs_model
@pytest.mark.parametrize("h,w", [(1, 1), (9, 13), (300, 420)])
def test_real_model(h, w):
    """На плавном фоне пятно исчезает почти без следа."""
    y, x = np.mgrid[0:h, 0:w]
    clean = np.stack([60 + x * 0.3, 80 + y * 0.3, 120 + x * 0.1], axis=-1).astype(np.uint8)
    dirty = clean.copy()
    spot = erase.draw_stroke(w, h, [(w / 2, h / 2)], min(h, w) / 10)
    dirty[spot] = (255, 0, 0)
    mask = erase.draw_stroke(w, h, [(w / 2, h / 2)], min(h, w) / 7)
    eraser = erase.Eraser("cpu")
    eraser.load()
    if mask.all():
        return
    part, px, py = erase.erase(dirty, mask, eraser.run)
    dirty[py:py + part.shape[0], px:px + part.shape[1]] = part
    if h == 300:
        assert np.abs(dirty.astype(int) - clean)[mask].mean() < 6


@needs_model
def test_server_erases(tmp_path):
    Image.new("RGB", (120, 90), "blue").save(tmp_path / "a.png")
    p = subprocess.Popen([sys.executable, "-m", "upscaler.server"], cwd=core.ROOT, encoding="utf-8",
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    for key, points in (("ok", [[60, 40]]), ("outside", [[500, 40]])):
        p.stdin.write(json.dumps({"cmd": "erase", "device": "cpu", "key": key, "path": str(tmp_path / "a.png"), "strokes": [{"points": points, "radius": 10}],
                                  "target": str(tmp_path / f"{key}.png"), "edits": [], "areas": []}) + "\n")
    p.stdin.flush()
    events = []
    while len(events) < 2:
        e = json.loads(p.stdout.readline())
        if e["event"] == "erased":
            events.append(e)
    p.stdin.close()
    assert p.wait(60) == 0
    ok, outside = events
    assert ok["error"] is None and [ok[k] for k in ("x", "y", "width", "height")] == [50, 30, 21, 21] and (tmp_path / "ok.png").exists()
    assert "за пределами" in outside["error"]
