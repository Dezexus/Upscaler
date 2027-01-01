import json
import subprocess
import sys
import threading
from pathlib import Path

import numpy as np
import pytest
from PIL import Image

from upscaler import core


def nearest(tile):
    return tile.repeat(4, 0).repeat(4, 1).astype(np.float32) / 255


class OutOfMemoryError(RuntimeError):
    pass


class FakeUpscaler(core.Upscaler):
    def __init__(self, tile=64, max_tile=10**9):
        super().__init__("cpu", tile)
        self.max_tile = max_tile

    def load(self, name):
        pass

    def run_tile(self, tile):
        if max(tile.shape[:2]) > self.max_tile:
            raise OutOfMemoryError
        return nearest(tile)


def noise(h, w, c=3):
    return np.random.default_rng(0).integers(0, 256, (h, w, c), np.uint8)


def files(folder):
    return sorted(p.name for p in folder.iterdir())


@pytest.mark.parametrize("h,w", [(1, 1), (64, 64), (65, 64), (100, 300), (257, 129), (333, 111)])
@pytest.mark.parametrize("tile", [64, 96, 128])
def test_tiles_equal_whole(h, w, tile):
    rgb = noise(h, w)
    assert np.array_equal(core.upscale_array(rgb, nearest, 4, tile), rgb.repeat(4, 0).repeat(4, 1))


def test_2x_model():
    rgb = noise(300, 170)
    small = lambda t: t.repeat(2, 0).repeat(2, 1).astype(np.float32) / 255
    assert np.array_equal(core.upscale_array(rgb, small, 2, 64), rgb.repeat(2, 0).repeat(2, 1))


def test_2x_model_refuses_4x(tmp_path):
    Image.fromarray(noise(20, 20)).save(tmp_path / "a.png")
    up = FakeUpscaler()
    up.scale = 2
    with pytest.raises(core.UpscaleError, match="2x"):
        core.process_file(tmp_path / "a.png", up, "m", "4x", "png")
    assert files(tmp_path) == ["a.png"]


@pytest.mark.parametrize("name,scale", [
    ("4x_Foo.pth", 4), ("2x-Bar.safetensors", 2), ("RealESRGAN_x4plus.pth", 4), ("12x.pth", None), ("plain.pth", None)])
def test_model_scale(name, scale):
    assert core.model_scale(name) == scale


def test_list_and_add_models(tmp_path, monkeypatch):
    folder = tmp_path / "models"
    folder.mkdir()
    monkeypatch.setattr(core, "MODELS_DIR", folder)
    for name in ("4x_own.pth", "4xRealWebPhoto_v4_dat2.safetensors", "readme.txt", "noscale.pth"):
        (folder / name).write_bytes(b"1")
    assert [m["own"] for m in core.list_models()] == [False, True]
    assert [m["file"] for m in core.list_models()] == ["4xRealWebPhoto_v4_dat2.safetensors", "4x_own.pth"]
    source = tmp_path / "моя.pth"
    source.write_bytes(b"garbage")
    with pytest.raises(core.UpscaleError, match="не открывается"):
        core.add_model(source)
    assert len(files(folder)) == 4


def test_weights_sum_to_one():
    for tile in (64, 128, 512):
        for length in range(tile + 1, tile * 4, 7):
            total = np.zeros(length * 4)
            for s, e, w in core._split(length, 4, tile, min(32, tile // 4)):
                total[s * 4:e * 4] += w
            assert np.allclose(total, 1, atol=1e-6)


def test_oom_shrinks_tile():
    up = FakeUpscaler(tile=512, max_tile=128)
    rgb = noise(300, 300)
    assert np.array_equal(up.upscale(rgb), rgb.repeat(4, 0).repeat(4, 1))
    assert up.tile == 128


def test_oom_at_minimum_is_error():
    with pytest.raises(OutOfMemoryError):
        FakeUpscaler(tile=128, max_tile=10).upscale(noise(300, 300))


def test_names_never_overwrite(tmp_path):
    src = tmp_path / "Кот и пёс.png"
    Image.fromarray(noise(30, 40)).save(src)
    before = src.read_bytes()
    for _ in range(3):
        core.process_file(src, FakeUpscaler(), "art", "4x", "png")
    assert files(tmp_path) == ["Кот и пёс.png", "Кот и пёс_4x.png", "Кот и пёс_4x_2.png", "Кот и пёс_4x_3.png"]
    assert src.read_bytes() == before


def test_cancel_leaves_nothing(tmp_path):
    src = tmp_path / "a.png"
    Image.fromarray(noise(200, 200)).save(src)
    cancel = threading.Event()
    seen = []

    def progress(done, total):
        seen.append(done)
        if done == 2:
            cancel.set()

    with pytest.raises(core.Cancelled):
        core.process_file(src, FakeUpscaler(), "art", "4x", "png", cancel=cancel, progress=progress)
    assert seen[-1] == 2
    assert files(tmp_path) == ["a.png"]


def test_failed_save_leaves_nothing(tmp_path, monkeypatch):
    def broken(self, fp, *a, **k):
        open(fp, "wb").write(b"half")
        raise OSError("disk")

    im = Image.fromarray(noise(8, 8))
    monkeypatch.setattr(Image.Image, "save", broken)
    with pytest.raises(OSError):
        core.save_image(im, None, tmp_path, "x", "png")
    assert files(tmp_path) == []


@pytest.mark.parametrize("scale", [2, 4])
def test_exif_rotation(tmp_path, scale):
    im = Image.new("RGB", (80, 40), "blue")
    im.paste("red", (0, 0, 40, 40))  # слева красный; поворот 6 -> красный сверху
    exif = Image.Exif()
    exif[0x0112] = 6
    im.save(tmp_path / "r.jpg", exif=exif, quality=95)
    assert core.plan_output(tmp_path / "r.jpg", f"{scale}x", "png") == (40 * scale, 80 * scale)
    with Image.open(core.process_file(tmp_path / "r.jpg", FakeUpscaler(), "art", f"{scale}x", "png")) as out:
        assert out.size == (40 * scale, 80 * scale)
        assert out.getexif().get(0x0112, 1) == 1
        r, _, b = out.convert("RGB").getpixel((20 * scale, 10 * scale))
        assert r > 200 and b < 60


@pytest.mark.parametrize("fmt,mode", [("png", "RGBA"), ("webp", "RGBA"), ("jpg", "RGB")])
def test_transparency(tmp_path, fmt, mode):
    im = Image.new("RGBA", (40, 40), (0, 0, 0, 0))
    im.paste((255, 0, 0, 255), (10, 10, 30, 30))
    im.save(tmp_path / "a.png")
    with Image.open(core.process_file(tmp_path / "a.png", FakeUpscaler(), "art", "4x", fmt)) as out:
        assert out.mode == mode and out.size == (160, 160)
        corner, center = out.getpixel((2, 2)), out.getpixel((80, 80))
        assert center[0] > 240 and center[1] < 15
        assert corner[3] == 0 if mode == "RGBA" else min(corner) > 240
        if fmt == "png":  # нет тёмной каймы по краю
            a = np.asarray(out).astype(int)
            assert a[..., 0][a[..., 3] > 0].min() > 240


@pytest.mark.parametrize("fmt,mode", [("png", "L"), ("jpg", "L"), ("webp", "RGB")])
def test_gray(tmp_path, fmt, mode):
    Image.fromarray(noise(40, 50, 1)[..., 0]).save(tmp_path / "g.png")
    with Image.open(core.process_file(tmp_path / "g.png", FakeUpscaler(), "art", "2x", fmt)) as out:
        assert out.mode == mode and out.size == (100, 80)


def test_gray_16bit(tmp_path):
    Image.fromarray(np.full((20, 20), 32896, np.uint16)).save(tmp_path / "g.png")
    pic = core.load_image(tmp_path / "g.png")
    assert pic.gray and (pic.rgb == 128).all()


@pytest.mark.parametrize("fmt", ["png", "jpg", "webp"])
def test_icc_kept(tmp_path, fmt):
    from PIL import ImageCms
    icc = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
    Image.fromarray(noise(20, 20)).save(tmp_path / "i.png", icc_profile=icc)
    with Image.open(core.process_file(tmp_path / "i.png", FakeUpscaler(), "art", "2x", fmt)) as out:
        assert out.info["icc_profile"] == icc


def test_palette_and_cmyk(tmp_path):
    Image.fromarray(noise(20, 20)).quantize(16).save(tmp_path / "p.png")
    Image.new("CMYK", (20, 20), (0, 255, 255, 0)).save(tmp_path / "c.jpg")
    assert core.load_image(tmp_path / "p.png").rgb.shape == (20, 20, 3)
    r, g, b = core.load_image(tmp_path / "c.jpg").rgb[10, 10]
    assert r > 200 and g < 60 and b < 60


def test_broken_files(tmp_path):
    (tmp_path / "text.png").write_text("это не картинка", "utf-8")
    Image.fromarray(noise(100, 100)).save(tmp_path / "ok.png")
    (tmp_path / "cut.png").write_bytes((tmp_path / "ok.png").read_bytes()[:9000])
    for name in ("text.png", "cut.png"):
        with pytest.raises(Exception) as e:
            core.process_file(tmp_path / name, FakeUpscaler(), "art", "4x", "png")
        assert "повреждён" in core.explain_error(e.value)


def test_format_limit(tmp_path):
    Image.new("RGB", (5000, 10)).save(tmp_path / "w.png")
    with pytest.raises(core.UpscaleError, match="WEBP"):
        core.plan_output(tmp_path / "w.png", "4x", "webp")


@pytest.mark.parametrize("w,h,size,expected", [
    (1000, 500, "1x", (1000, 500)),
    (1000, 500, "4K", (3840, 1920)),
    (500, 1000, "4K", (1920, 3840)),
    (6000, 4000, "4K", (3840, 2560)),     # уменьшение
    (100, 50, "4K", (400, 200)),          # больше 4x не увеличивается
    (1000, 1000, "A4", (2480, 2480)),     # на лист помещается по короткой стороне
    (1000, 700, "10x15", (1687, 1181)),
    (999, 333, "1500px", (1500, 500)),
])
def test_output_size(w, h, size, expected):
    assert core.output_size(w, h, size) == expected


@pytest.mark.parametrize("size", ["3x", "0px", "", "abc"])
def test_unknown_size(size):
    with pytest.raises(core.UpscaleError):
        core.output_size(10, 10, size)


@pytest.mark.parametrize("size,expected,name", [
    ("1x", (200, 100), "a_1x.png"), ("300px", (300, 150), "a_300px.png"), ("150px", (150, 75), "a_150px.png"),
    ("4K", (800, 400), "a_4x.png"),
])
def test_exact_files(tmp_path, size, expected, name):
    Image.fromarray(noise(100, 200, 4)).save(tmp_path / "a.png")
    out = core.process_file(tmp_path / "a.png", FakeUpscaler(), "art", size, "png")
    assert out.name == name
    with Image.open(out) as im:
        assert (im.size, im.mode) == (expected, "RGBA")


@pytest.mark.parametrize("fmt", ["png", "jpg"])
def test_print_dpi(tmp_path, fmt):
    Image.fromarray(noise(700, 1000)).save(tmp_path / "a.png")
    with Image.open(core.process_file(tmp_path / "a.png", FakeUpscaler(), "art", "10x15", fmt)) as im:
        assert im.size == (1687, 1181)
        assert round(im.info["dpi"][0]) == 300


def test_1x_has_no_seams():
    """Фрагменты в режиме 1x дают то же, что уменьшенный целый результат."""
    y, x = np.mgrid[0:300, 0:300]
    rgb = np.stack([x * 0.8, y * 0.8, 120 + 60 * np.sin(x / 9)], axis=-1).astype(np.uint8)
    tiles = FakeUpscaler(tile=128).upscale(rgb, enlarge=False)
    whole = FakeUpscaler(tile=400).upscale(rgb, enlarge=False)
    assert tiles.shape == rgb.shape
    assert np.abs(tiles.astype(int) - whole).max() <= 1
    assert np.abs(tiles.astype(int) - rgb).max() <= 2


@pytest.mark.parametrize("size", ["1x", "4x", "777px"])
def test_preview_matches_result(tmp_path, size):
    y, x = np.mgrid[0:300, 0:400]
    Image.fromarray(np.stack([x * 0.6, y * 0.8, x * 0.3 + y * 0.3], axis=-1).astype(np.uint8)).save(tmp_path / "a.png")
    core.process_preview(tmp_path / "a.png", FakeUpscaler(), "art", size, (100, 80, 120, 90), tmp_path / "p.png")
    full = Image.open(core.process_file(tmp_path / "a.png", FakeUpscaler(), "art", size, "png"))
    k = core.output_factor(400, 300, size)
    part = np.asarray(Image.open(tmp_path / "p.png")).astype(int)
    left, top = round(100 * k), round(80 * k)
    same = np.asarray(full.crop((left, top, left + part.shape[1], top + part.shape[0]))).astype(int)
    assert part.shape[:2] == (round(90 * k), round(120 * k))
    assert np.abs(part - same).max() <= 4


def photo_exif(make="Камера"):
    exif = Image.Exif()
    exif[271], exif[0x0112], exif[256] = make.encode(), 6, 80
    exif.get_ifd(core.EXIF_IFD).update({0x9003: "2024:05:06 07:08:09", 0xA002: 80, 0x927C: b"maker"})
    exif.get_ifd(core.GPS_IFD).update({1: "N", 2: (55.0, 45.0, 0.0)})
    return exif


@pytest.mark.parametrize("source", ["jpg", "png", "webp", "tif", "heic", "avif"])
@pytest.mark.parametrize("fmt", ["png", "jpg", "webp"])
def test_exif_kept(tmp_path, source, fmt):
    src = tmp_path / f"a.{source}"
    im = Image.new("RGB", (80, 64), "blue")
    make = "Camera" if source in ("tif", "avif") else "Камера"  # эти файлы Pillow пишет только с ASCII
    im.info["exif"] = photo_exif(make).tobytes()  # для HEIC: поворот записывается в сам файл
    im.save(src, exif=im.info["exif"])
    with Image.open(core.process_file(src, FakeUpscaler(), "art", "2x", fmt)) as im:
        exif = im.getexif()
        assert im.size == (128, 160)  # поворот уже применён
        assert exif[271].encode("latin-1").decode() == make and 0x0112 not in exif and 256 not in exif
        inner = exif.get_ifd(core.EXIF_IFD)
        assert inner[0x9003] == "2024:05:06 07:08:09"
        assert (inner[0xA002], inner[0xA003]) == im.size and 0x927C not in inner
        assert exif.get_ifd(core.GPS_IFD)[1] == "N" and exif.get_ifd(core.GPS_IFD)[2][0] == 55


@pytest.mark.parametrize("fmt", ["jpg", "webp"])
def test_quality_and_no_gps(tmp_path, fmt):
    Image.fromarray(noise(64, 80)).save(tmp_path / "a.jpg", exif=photo_exif())
    low, high = (core.process_file(tmp_path / "a.jpg", FakeUpscaler(), "art", "2x", fmt, quality=q, meta="no_gps") for q in (60, 95))
    assert low.stat().st_size < high.stat().st_size * 0.8
    with Image.open(high) as im:
        assert core.GPS_IFD not in im.getexif() and not im.getexif().get_ifd(core.GPS_IFD)
        assert im.getexif().get_ifd(core.EXIF_IFD)[0x9003] == "2024:05:06 07:08:09"


@pytest.mark.parametrize("fmt", ["png", "jpg", "webp"])
def test_no_exif(tmp_path, fmt):
    Image.fromarray(noise(64, 80)).save(tmp_path / "a.jpg", exif=photo_exif())
    with Image.open(core.process_file(tmp_path / "a.jpg", FakeUpscaler(), "art", "2x", fmt, meta="none")) as im:
        assert not im.getexif() and "exif" not in im.info


@pytest.mark.parametrize("suffix,name", [
    ("_{size}", "a_2x.png"), ("_{size}_{model}", "a_2x_Фото.png"), (" big?/", "a big.png"), ("", "a_2.png")])
def test_suffix(tmp_path, suffix, name):
    Image.new("RGB", (10, 10)).save(tmp_path / "a.png")
    model = "4xRealWebPhoto_v4_dat2.safetensors"
    assert core.process_file(tmp_path / "a.png", FakeUpscaler(), model, "2x", "png", suffix=suffix).name == name


def test_exif_print_dpi(tmp_path):
    Image.new("RGB", (1000, 700)).save(tmp_path / "a.jpg", exif=photo_exif())
    with Image.open(core.process_file(tmp_path / "a.jpg", FakeUpscaler(), "art", "10x15", "jpg")) as im:
        assert im.getexif()[282] == 300 and round(im.info["dpi"][0]) == 300


def test_bad_exif_is_not_fatal(tmp_path):
    Image.new("RGB", (30, 30)).save(tmp_path / "a.jpg", exif=b"Exif\0\0MM\0*\xff\xff\xff\xffgarbage")
    assert core.process_file(tmp_path / "a.jpg", FakeUpscaler(), "art", "2x", "jpg").exists()


@pytest.mark.parametrize("ext", ["heic", "avif"])
def test_phone_formats(tmp_path, ext):
    im = Image.new("RGB", (80, 64), "blue")
    im.paste("red", (0, 0, 40, 64))
    exif = Image.Exif()
    exif[0x0112] = 6  # красный окажется сверху
    im.info["exif"] = exif.tobytes()
    im.save(tmp_path / f"a.{ext}", exif=im.info["exif"], quality=95)
    assert core.read_size(tmp_path / f"a.{ext}") == (64, 80)
    core.decode_for_view(tmp_path / f"a.{ext}", 40, tmp_path / "v.png")
    with Image.open(tmp_path / "v.png") as view:
        assert view.size == (32, 40)
        assert view.getpixel((16, 5))[0] > 200 and view.getpixel((16, 35))[2] > 200


def test_subfolders(tmp_path):
    source, out = tmp_path / "in", tmp_path / "out"
    (source / "x" / "y").mkdir(parents=True)
    out.mkdir()
    for folder in (source, source / "x", source / "x" / "y"):
        Image.new("RGB", (10, 10)).save(folder / "a.png")
    found = core.list_images([source, source / "x" / "a.png"])
    assert sorted(sub for _, sub in found) == ["", "", "x", str(Path("x/y"))]
    results = [core.process_file(p, FakeUpscaler(), "art", "2x", "png", out, sub=sub) for p, sub in found[:3]]
    assert {str(r.relative_to(out)) for r in results} == {"a_2x.png", str(Path("x/a_2x.png")), str(Path("x/y/a_2x.png"))}
    beside = core.process_file(source / "x" / "a.png", FakeUpscaler(), "art", "2x", "png", sub="x")
    assert beside.parent == source / "x"


def test_server_protocol(tmp_path):
    """Настоящий процесс: список файлов и картинка для просмотра, затем выход по концу ввода."""
    (tmp_path / "in" / "x").mkdir(parents=True)
    Image.new("RGB", (80, 64), "red").save(tmp_path / "in" / "x" / "a.heic")
    commands = [{"cmd": "probe", "paths": [str(tmp_path / "in")]},
                {"cmd": "decode", "key": "k", "path": str(tmp_path / "in" / "x" / "a.heic"), "side": 40, "target": str(tmp_path / "v.png")}]
    p = subprocess.Popen([sys.executable, "-m", "upscaler.server"], cwd=core.ROOT, encoding="utf-8",
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    p.stdin.write("".join(json.dumps(c) + "\n" for c in commands))
    p.stdin.flush()
    events = {}
    while "decoded" not in events:
        e = json.loads(p.stdout.readline())
        events[e["event"]] = e
    p.stdin.close()
    assert p.wait(60) == 0
    item, = events["probed"]["items"]
    assert (item["sub"], item["width"], item["height"], item["error"]) == ("x", 80, 64, None)
    assert events["decoded"]["error"] is None and (tmp_path / "v.png").exists()


@pytest.mark.parametrize("length", [385, 625, 800, 1000, 4000])
def test_fitted_tile_covers(length):
    tile = core._fit_tile(length, 384, 64)
    before, after = core._split(length, 1, 384, 64), core._split(length, 1, tile, 64)
    assert tile <= 384 and tile % 16 == 0 and len(before) == len(after)
    assert after[0][0] == 0 and after[-1][1] == length
    assert all(b[0] <= a[1] - 64 for a, b in zip(after, after[1:]))  # перекрытие не меньше положенного


def tiny_model(kind):
    import torch
    from spandrel.architectures.ATD.__arch.atd_arch import ATD
    from spandrel.architectures.DAT.__arch.DAT import DAT
    from spandrel.architectures.DRCT.__arch.drct_arch import DRCT
    from spandrel.architectures.HAT.__arch.HAT import HAT
    torch.manual_seed(0)
    common = dict(img_size=32, embed_dim=30, depths=(2,), num_heads=(2,), window_size=8, upscale=2, upsampler="pixelshuffle", img_range=1.0)
    if kind == "ATD":
        return ATD(**common, num_tokens=8, category_size=32, reducted_dim=4, convffn_kernel_size=5).eval()
    if kind == "DRCT":
        return DRCT(**common, gc=10).eval()
    if kind == "DAT":  # со сдвигом окон здесь третий слой
        return DAT(img_size=32, embed_dim=32, split_size=[8, 16], depth=[3], num_heads=[4], expansion_factor=2,
                   upscale=2, upsampler="pixelshuffle", img_range=1.0).eval()
    return HAT(**common, compress_ratio=3, squeeze_factor=5, overlap_ratio=0.5, conv_scale=0.01).eval()


@pytest.mark.parametrize("kind", ["HAT", "DRCT", "ATD", "DAT"])
@pytest.mark.parametrize("batch,h,w", [(1, 32, 48), (2, 40, 24)])
def test_fast_attention_is_the_same(kind, batch, h, w):
    import torch
    from upscaler import fast
    model = tiny_model(kind)
    x = torch.rand(batch, 3, h, w)
    with torch.inference_mode():
        expected = model(x)
        fast.accelerate(model)
        assert any("forward" in m.__dict__ for m in model.modules())
        for _ in range(2):  # второй раз - с готовыми масками
            assert torch.allclose(model(x), expected, atol=1e-4)


def test_color_comes_from_source():
    import torch
    up = core.Upscaler("cpu")
    tint = torch.tensor([0.9, 1.0, 1.1]).view(1, 3, 1, 1)
    up.model = lambda x: x.repeat_interleave(4, 2).repeat_interleave(4, 3) * tint + 0.03
    tile = np.broadcast_to(np.linspace(60, 180, 80)[None, :, None], (70, 80, 3)).astype(np.uint8)
    out = up.run_tile(tile)
    small = out.reshape(70, 4, 80, 4, 3).mean((1, 3))
    assert np.abs(small - tile / 255).max() < 0.01

    # детали модели остаются: шахматка в один пиксель результата не меняет среднего цвета
    grid = ((torch.arange(280)[:, None] + torch.arange(320)) % 2 - 0.5) * 0.2
    up.model = lambda x: x.repeat_interleave(4, 2).repeat_interleave(4, 3) + grid
    detail = up.run_tile(np.full((70, 80, 3), 128, np.uint8))
    assert np.allclose(detail[..., 0], 128 / 255 + grid.numpy(), atol=1e-4)


def test_strength():
    import torch
    up = core.Upscaler("cpu")
    grid = ((torch.arange(280)[:, None] + torch.arange(320)) % 2 - 0.5) * 0.2
    up.model = lambda x: x.repeat_interleave(4, 2).repeat_interleave(4, 3) + grid
    flat = np.full((70, 80, 3), 128, np.uint8)
    for strength in (0, 0.5, 1):
        up.strength = strength
        assert np.allclose(up.run_tile(flat)[..., 0], 128 / 255 + grid.numpy() * strength, atol=1e-4)


def test_nan_switches_half_attention_off():
    import torch
    from upscaler import fast
    up = core.Upscaler("cpu")
    up.scale = 1
    up.model = lambda x: x * float("nan") if fast.half else x
    fast.half = True
    tile = noise(70, 80)
    assert np.allclose(up.run_tile(tile), tile / 255, atol=1e-6) and not fast.half
    up.model = lambda x: x * float("nan")
    with pytest.raises(core.UpscaleError, match="испорченный"):
        up.run_tile(tile)
    fast.half = True
