"""Обработка картинок: чтение, увеличение по фрагментам, сохранение. Без интерфейса."""
import ctypes
import errno
import gc
import io
import logging
import math
import os
import re
import shutil
import sys
import threading
import uuid
from dataclasses import dataclass
from logging.handlers import RotatingFileHandler
from pathlib import Path

import numpy as np
import pillow_heif
from PIL import Image, ImageCms, ImageFilter, ImageOps, UnidentifiedImageError

# torch импортируется внутри функций: он грузится несколько секунд,
# а список файлов окну нужен сразу.

ROOT = Path(__file__).resolve().parent.parent
MODELS_DIR = ROOT / "models"

MODEL_SUFFIXES = {".safetensors", ".pth"}
# Названия известных моделей. Остальные файлы из папки models
# показываются под именем файла; масштаб берётся из имени (2x, 4x).
KNOWN_MODELS = {
    "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.safetensors": "Иллюстрация",
    "4xRealWebPhoto_v4_dat2.safetensors": "Фото",
}
ERASE_MODEL = "lama.safetensors"  # не увеличивает, а удаляет объекты, см. erase.py

EXTENSIONS = {".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".avif"}
FORMATS = {"png": "PNG", "jpg": "JPEG", "webp": "WEBP"}
QUALITY = 95  # JPG и WEBP, от 1 до 100
SUFFIX = "_{size}"  # окончание имени результата; можно ещё {model}
META = ("all", "no_gps", "none")  # данные о съёмке: все, без места, никаких
MAX_SIDE = {"jpg": 65500, "webp": 16383}

# Размер результата задаётся строкой: "1x", "2x", "4x", имя из этого списка или "5000px" (длинная сторона).
# Картинка вписывается в размер с сохранением пропорций. Больше MAX_SCALE раз не увеличивается.
MAX_SCALE = 4
AS_IS = "edit"  # вместо размера: сохранить без нейросети, только с правками и в нужном формате
PRESETS = {  # название, длинная сторона, короткая (None - любая), DPI
    "2K": ("2K — 2560 px", 2560, None, None),
    "4K": ("4K — 3840 px", 3840, None, None),
    "8K": ("8K — 7680 px", 7680, None, None),
    "10x15": ("Фото 10×15 см, 300 dpi", 1772, 1181, 300),
    "A4": ("Лист A4, 300 dpi", 3508, 2480, 300),
    "A3": ("Лист A3, 300 dpi", 4961, 3508, 300),
}

TILE = 384  # на 12 ГБ быстрее всего: при 512 память почти кончается и скорость падает вдвое
MIN_TILE = 64
COLOR_SIGMA = 2  # размытие при коррекции цвета, в пикселях исходника
OVERLAP = 64  # половина - плавный переход, остальное - контекст для модели по краям

Image.MAX_IMAGE_PIXELS = None  # большие картинки пользователя - не атака
pillow_heif.register_heif_opener()  # HEIC с iPhone; AVIF Pillow читает сам
log = logging.getLogger("upscaler")


class Cancelled(Exception):
    """Пользователь нажал «Стоп»."""


class UpscaleError(Exception):
    """Ошибка, текст которой можно показать пользователю как есть."""


def setup_logging():
    handler = RotatingFileHandler(ROOT / "upscaler.log", maxBytes=1_000_000, backupCount=1, encoding="utf-8")
    handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
    log.addHandler(handler)
    log.setLevel(logging.INFO)


def explain_error(e):
    """Понятный текст ошибки для пользователя."""
    if isinstance(e, UpscaleError):
        return str(e)
    if isinstance(e, UnidentifiedImageError):
        return "Файл повреждён или это не картинка"
    if isinstance(e, FileNotFoundError):
        return "Файл или папка не найдены"
    if isinstance(e, PermissionError):
        return "Нет доступа к файлу или папке"
    if isinstance(e, MemoryError):
        return "Не хватило оперативной памяти: картинка слишком большая"
    if isinstance(e, OSError) and e.errno == errno.ENOSPC:
        return "На диске закончилось место"
    if type(e).__name__ == "OutOfMemoryError":
        return "Не хватило видеопамяти даже для маленького фрагмента. Закройте игры и другие программы"
    return "Не удалось обработать файл. Подробности в upscaler.log"


# ---------- модели ----------

def model_scale(name):
    """Во сколько раз увеличивает модель, по имени файла: 2x-..., 4x_..., ..._x4."""
    m = re.search(r"(?<![0-9])([2348])x|x([2348])(?![0-9])", name, re.IGNORECASE)
    return int(m[1] or m[2]) if m else None


def list_models():
    """Модели из папки models: сначала известные, потом свои."""
    order = list(KNOWN_MODELS)
    files = [f.name for f in MODELS_DIR.glob("*") if f.suffix.lower() in MODEL_SUFFIXES and f.name != ERASE_MODEL]
    files.sort(key=lambda n: (order.index(n) if n in order else len(order), n.lower()))
    result = []
    for name in files:
        scale = model_scale(name)
        if scale is None:
            log.warning("модель пропущена, в имени нет масштаба (2x, 4x): %s", name)
            continue
        known = name in KNOWN_MODELS
        result.append({"file": name, "title": KNOWN_MODELS[name] if known else Path(name).stem,
                       "hint": "" if known else "Своя модель", "scale": scale, "own": not known})
    return result


def read_model(path):
    """Загружает модель в ОЗУ и проверяет, что она подходит."""
    import spandrel
    import spandrel_extra_arches

    if not path.is_file():
        raise UpscaleError(f"Не найдена модель {path.name} в папке models")
    spandrel_extra_arches.install(ignore_duplicates=True)
    try:
        model = spandrel.ModelLoader(device="cpu").load_from_file(path)
    except Exception as e:
        raise UpscaleError(f"Модель {path.name} не открывается: файл повреждён или такой тип не поддерживается") from e
    if not isinstance(model, spandrel.ImageModelDescriptor) or model.input_channels != 3 or model.output_channels != 3:
        raise UpscaleError(f"Модель {path.name} не подходит: нужна модель увеличения цветных картинок")
    if model.scale < 2:
        raise UpscaleError(f"Модель {path.name} не увеличивает картинку")
    return model


def add_model(path):
    """Проверяет файл и копирует его в папку models. Возвращает имя файла там."""
    path = Path(path)
    scale = read_model(path).scale
    name = path.name if model_scale(path.name) == scale else f"{scale}x_{path.name}"
    target = MODELS_DIR / name
    if target.exists():
        if target.samefile(path) or target.stat().st_size == path.stat().st_size:
            return name  # уже добавлена
        raise UpscaleError(f"В папке models уже есть другая модель с именем {name}")
    tmp = target.with_name(target.name + ".tmp")
    try:
        shutil.copyfile(path, tmp)
        os.rename(tmp, target)
    finally:
        tmp.unlink(missing_ok=True)
    return name


# ---------- чтение ----------

@dataclass
class Picture:
    rgb: np.ndarray            # H x W x 3, uint8
    alpha: np.ndarray | None   # H x W, uint8
    gray: bool
    icc: bytes | None
    exif: Image.Exif | None = None


def list_images(paths):
    """Файлы и папки -> список (картинка, её подпапка внутри указанной папки).
    Явно указанные файлы не фильтруются."""
    found = []
    for p in map(Path, paths):
        if p.is_dir():
            files = sorted(f for f in p.rglob("*") if f.suffix.lower() in EXTENSIONS and f.is_file())
            found += [(f, "" if f.parent == p else str(f.parent.relative_to(p))) for f in files]
        else:
            found.append((p, ""))
    return found


def read_size(path):
    """Размер с учётом поворота EXIF; читается только заголовок."""
    with Image.open(path) as im:
        w, h = im.size
        # именно базовый getexif: у PNG свой, он распаковывает всю картинку
        if Image.Image.getexif(im).get(0x0112, 1) in (5, 6, 7, 8):
            w, h = h, w
    return w, h


def output_factor(w, h, size):
    """Во сколько раз изменится картинка. Окно считает так же: OutputSize.cs."""
    if size == AS_IS:
        return 1
    if size in ("1x", "2x", "4x"):
        return int(size[0])
    if size in PRESETS:
        _, long, short, _ = PRESETS[size]
    elif m := re.fullmatch(r"([1-9]\d{1,4})px", size):
        long, short = int(m[1]), None
    else:
        raise UpscaleError(f"Неизвестный размер: {size}")
    k = long / max(w, h)
    if short:
        k = min(k, short / min(w, h))
    return min(k, MAX_SCALE)


def output_size(w, h, size):
    k = output_factor(w, h, size)
    return max(1, round(w * k)), max(1, round(h * k))


def plan_output(path, size, fmt):
    """Итоговый размер; ошибка, если формат такой размер не вмещает."""
    w, h = output_size(*read_size(path), size)
    limit = MAX_SIDE.get(fmt)
    if limit and max(w, h) > limit:
        raise UpscaleError(f"{fmt.upper()} не вмещает {w}×{h}: предел {limit} пикселей по стороне. Выберите PNG")
    return w, h


def _to_srgb(im, icc):
    src = ImageCms.ImageCmsProfile(io.BytesIO(icc))
    return ImageCms.profileToProfile(im, src, ImageCms.createProfile("sRGB"), outputMode="RGB")


def load_image(path, meta="all", edits=()):
    """edits - правки из erase.py: [{"file", "x", "y"}], накладываются по порядку."""
    with Image.open(path) as im:
        try:
            im.load()
        except (OSError, SyntaxError, ValueError) as e:
            raise UpscaleError("Файл повреждён или записан не полностью") from e
        icc = im.info.get("icc_profile")
        exif = None if meta == "none" else _read_exif(im, path, meta != "no_gps")
        im = ImageOps.exif_transpose(im)

    if im.mode.startswith("I;16") or im.mode == "I":  # 16 бит, чёрно-белая
        im = Image.fromarray((np.clip(np.asarray(im).astype(np.int32), 0, 65535) >> 8).astype(np.uint8))
    elif im.mode == "CMYK":  # профиль CMYK к результату в RGB не подходит, цвета переводим в sRGB
        if icc:
            try:
                im = _to_srgb(im, icc)
            except ImageCms.PyCMSError:
                log.warning("не удалось применить профиль CMYK: %s", path)
        icc = None

    gray = im.mode in ("1", "L", "LA", "La")
    alpha = None
    if im.has_transparency_data:
        im = im.convert("RGBA")
        alpha = np.asarray(im.getchannel("A")).copy()
        if alpha.min() == 255:
            alpha = None
        else:
            im = _fill_transparent(im, alpha)
    pic = Picture(np.asarray(im.convert("RGB")), alpha, gray, icc, exif)
    _apply_edits(pic, edits)
    return pic


def _apply_edits(pic, edits):
    if not edits:
        return
    pic.rgb = pic.rgb.copy()
    for e in edits:
        try:
            with Image.open(e["file"]) as im:
                part = np.asarray(im.convert("RGBA"))
        except OSError as error:
            raise UpscaleError("Удаление объектов не сохранилось: отмените его и закрасьте объекты заново") from error
        place = np.s_[e["y"]:e["y"] + part.shape[0], e["x"]:e["x"] + part.shape[1]]
        pic.rgb[place] = part[..., :3]
        if pic.alpha is not None:
            pic.alpha[place] = part[..., 3]


# Что переносится в результат. Остальное описывает сам исходный файл (поворот, размеры,
# миниатюра, у TIFF - расположение данных) и для результата неверно.
EXIF_TAGS = [270, 271, 272, 305, 306, 315, 18246, 18249, 33432,  # описание, камера, программа, дата, автор, оценка, права
             40091, 40092, 40093, 40094, 40095]                  # заголовок, заметки, автор, метки и тема из Windows
EXIF_IFD, GPS_IFD = 0x8769, 0x8825
EXIF_SKIP = [0x927C, 0xA005, 0xA002, 0xA003]  # данные производителя (внутри ссылки на старый файл), размеры


class _RawText(str):
    """Pillow читает строки EXIF как latin-1, а пишет как ASCII, и «Камера» стала бы «??????».
    Такая строка записывается теми же байтами, что были в исходнике."""

    def encode(self, encoding="utf-8", errors="strict"):
        return super().encode("latin-1", "replace")


def _raw(value):
    return _RawText(value) if isinstance(value, str) and not value.isascii() else value


def _read_exif(im, path, gps):
    """Дата съёмки, камера, место (если gps) и подписи. Испорченный EXIF обработке не мешает."""
    try:
        source, exif = im.getexif(), Image.Exif()
        for tag in EXIF_TAGS:
            if tag in source:
                exif[tag] = _raw(source[tag])
        for ifd in (EXIF_IFD, GPS_IFD) if gps else (EXIF_IFD,):
            values = {k: _raw(v) for k, v in source.get_ifd(ifd).items() if k not in EXIF_SKIP}
            if values:
                exif.get_ifd(ifd).update(values)
        exif.tobytes()  # проверка, что всё это можно записать
        return exif if len(exif) or exif.get_ifd(EXIF_IFD) or exif.get_ifd(GPS_IFD) else None
    except Exception as e:
        log.warning("EXIF не прочитан: %s: %r", path, e)
        return None


def _exif_bytes(exif, size, dpi):
    """EXIF для результата: с новыми размерами и, если задано, плотностью печати."""
    exif.get_ifd(EXIF_IFD).update({0xA002: size[0], 0xA003: size[1]})
    if dpi:
        exif[282], exif[283], exif[296] = float(dpi), float(dpi), 2
    data = exif.tobytes()
    if len(data) > 65000:  # больше в JPEG не помещается
        log.warning("EXIF слишком большой, не перенесён")
        return None
    return data


def _fill_transparent(im, alpha):
    """Под прозрачными пикселями обычно чёрный цвет, и модель втянула бы его в края
    рисунка тёмной каймой. Продолжаем туда цвет соседних видимых пикселей."""
    blurred = im.convert("RGBa").filter(ImageFilter.BoxBlur(8)).convert("RGBA").convert("RGB")
    rgb = np.where(alpha[..., None] == 0, np.asarray(blurred), np.asarray(im.convert("RGB")))
    return Image.fromarray(rgb)


# ---------- увеличение ----------

def free_vram():
    """Свободная и вся видеопамять по данным драйвера NVIDIA, None при неудаче.
    torch.cuda.mem_get_info в Windows не учитывает память, занятую другими программами."""
    class Memory(ctypes.Structure):
        _fields_ = [("total", ctypes.c_ulonglong), ("free", ctypes.c_ulonglong), ("used", ctypes.c_ulonglong)]

    try:
        nvml = ctypes.CDLL("nvml.dll")
        device, memory = ctypes.c_void_p(), Memory()
        if (nvml.nvmlInit_v2() or nvml.nvmlDeviceGetHandleByIndex_v2(0, ctypes.byref(device))
                or nvml.nvmlDeviceGetMemoryInfo(device, ctypes.byref(memory))):
            return None
        return memory.free, memory.total
    except (OSError, AttributeError):
        return None


def _match_color(y, x, scale):
    """Общий тон берётся из исходника x, детали остаются от модели: модели заметно сдвигают цвет.
    y и x - тензоры 1 x 3 x H x W, y больше в scale раз. Сравниваются размытые копии, поэтому
    мелкие следы сжатия не возвращаются (слабые цветные пятна - только при очень сильном JPEG)."""
    import torch
    import torch.nn.functional as F

    diff = x - F.avg_pool2d(y, scale)
    r = 3 * COLOR_SIGMA
    k = torch.exp(-torch.arange(-r, r + 1, device=x.device, dtype=x.dtype) ** 2 / (2 * COLOR_SIGMA ** 2))
    k = (k / k.sum()).expand(3, 1, 1, -1)
    diff = F.conv2d(F.pad(diff, (r, r, r, r), mode="replicate"), k, groups=3)
    diff = F.conv2d(diff, k.transpose(2, 3), groups=3)
    return y + F.interpolate(diff, scale_factor=scale, mode="bilinear", align_corners=False)


class Upscaler:
    """Держит в памяти одну модель и помнит, какой фрагмент помещается в видеопамять.
    Считает в FP32, а матрицы и внимание - быстрее, см. _accelerate и fast.py.
    autocast проверен и не годится: FP16 даёт NaN, BF16 искажает результат."""

    def __init__(self, device="cuda", tile=None):
        self.device = device
        self.start_tile = self.tile = tile or (TILE if device == "cuda" else 256)
        self.name = None
        self.model = None
        self.strength = 1  # доля нейросети в результате, остальное - обычное увеличение
        self.scale = 4  # во сколько раз увеличивает загруженная модель

    def load(self, name):
        """name - имя файла в папке models."""
        if self.name == name:
            return
        self.name = self.model = None
        gc.collect()
        if self.device == "cuda":
            import torch
            torch.cuda.empty_cache()
        model = read_model(MODELS_DIR / name)
        model.model.float()
        self.model = model.to(self.device).eval()
        self.name, self.scale, self.tile = name, model.scale, self.start_tile
        self._accelerate()

    def _accelerate(self):
        """В 2-5 раз быстрее; отличия от полного расчёта в FP32 - сотые доли уровня яркости."""
        import torch

        # тензорные ядра видеокарты: точность множителей ниже, но диапазон чисел как у FP32, NaN не появляется
        torch.backends.cuda.matmul.allow_tf32 = True
        try:
            from . import fast
            fast.half = True
            fast.accelerate(self.model.model)
        except (ImportError, AttributeError):  # другая версия spandrel
            log.exception("ускорение не включено, обработка пойдёт медленнее")

    def _half_attention_off(self):
        """True, если внимание считалось в FP16 и теперь переключено на FP32."""
        fast = sys.modules.get(f"{__package__}.fast")
        if fast is None or not fast.half:
            return False
        log.warning("модель дала NaN при внимании в FP16, считаю в FP32")
        fast.half = False
        return True

    def run_tile(self, tile):
        """uint8 HWC -> float32 HWC 0..1, увеличенный."""
        import torch

        h, w = tile.shape[:2]
        ph, pw = max(0, MIN_TILE - h), max(0, MIN_TILE - w)
        if ph or pw:  # крошечные картинки меньше окна модели
            tile = np.pad(tile, ((0, ph), (0, pw), (0, 0)), mode="edge")
        with torch.inference_mode():
            x = torch.from_numpy(np.ascontiguousarray(tile)).to(self.device)
            x = x.permute(2, 0, 1)[None].float() / 255
            y = _match_color(self.model(x).float(), x, self.scale)
            if self.strength < 1:
                plain = torch.nn.functional.interpolate(x, scale_factor=self.scale, mode="bicubic", align_corners=False)
                y = plain.lerp(y, self.strength)
            y = y[0, :, : h * self.scale, : w * self.scale].clamp(0, 1)
            y = y.permute(1, 2, 0).float().cpu().numpy()
        if not np.isfinite(y).all():
            if self._half_attention_off():
                return self.run_tile(tile[:h, :w])
            raise UpscaleError("Модель вернула испорченный результат")
        return y

    def limit_vram(self):
        """Windows при нехватке видеопамяти молча уходит в медленную общую память.
        Ограничиваем PyTorch свободной видеопамятью, чтобы получить ошибку и уменьшить фрагмент."""
        import torch

        torch.cuda.empty_cache()
        free, total = free_vram() or torch.cuda.mem_get_info()
        usable = free + torch.cuda.memory_reserved() - 300 * 2**20
        torch.cuda.set_per_process_memory_fraction(min(1.0, max(usable / total, 0.05)))

    def upscale(self, rgb, cancel=None, progress=None, enlarge=True):
        """uint8 HWC -> увеличенный uint8 HWC. При нехватке видеопамяти уменьшает фрагмент.
        enlarge=False: каждый фрагмент сразу уменьшается обратно, и большая картинка
        не занимает в памяти в 16 раз больше места."""
        run, scale = self.run_tile, self.scale
        if not enlarge and scale > 1:
            run, scale = lambda tile: _shrink(self.run_tile(tile), tile.shape), 1
        if self.device == "cuda":
            self.limit_vram()
        while True:
            try:
                return upscale_array(rgb, run, scale, self.tile, cancel, progress)
            except Exception as e:
                if type(e).__name__ != "OutOfMemoryError" or self.tile // 2 < MIN_TILE:
                    raise
            # вне except: иначе исключение удерживает тензоры в памяти
            self.tile //= 2
            log.warning("не хватило видеопамяти, фрагмент уменьшен до %d", self.tile)
            gc.collect()
            if self.device == "cuda":
                self.limit_vram()


def _shrink(tile, shape):
    """float32 HWC -> тот же фрагмент, уменьшенный до размера shape."""
    h, w = shape[:2]
    bands = [Image.fromarray(tile[..., c]).resize((w, h), Image.LANCZOS) for c in range(3)]
    return np.stack([np.asarray(b) for b in bands], axis=-1)


def _split(length, scale, tile, overlap):
    """Делит сторону на фрагменты. Для каждого: начало, конец и вес каждого пикселя результата.
    Стык проходит по середине перекрытия, поэтому края фрагментов, где модель не видит
    соседей, в результат не попадают. Сумма весов в любой точке равна 1."""
    if length <= tile:
        return [(0, length, np.ones(length * scale, np.float32))]
    n = math.ceil((length - overlap) / (tile - overlap))
    starts = [round(i * (length - tile) / (n - 1)) for i in range(n)]
    blend = overlap // 2
    ramp = ((np.arange(blend * scale) + 0.5) / (blend * scale)).astype(np.float32)
    parts = [(s, s + tile, np.ones(tile * scale, np.float32)) for s in starts]
    for (s0, e0, w0), (s1, _, w1) in zip(parts, parts[1:]):
        begin = (s1 + e0 - blend) // 2  # полоса плавного перехода
        a, b = (begin - s0) * scale, (begin - s1) * scale
        w0[a:a + len(ramp)] = 1 - ramp
        w0[a + len(ramp):] = 0
        w1[:b] = 0
        w1[b:b + len(ramp)] = ramp
    return parts


def _fit_tile(length, tile, overlap):
    """Наименьший фрагмент, которым сторона закрывается за то же число шагов: без лишних перекрытий.
    Кратен 16 - столько занимает окно модели."""
    if length <= tile:
        return tile
    n = math.ceil((length - overlap) / (tile - overlap))
    return min(tile, math.ceil((length + (n - 1) * overlap) / n / 16) * 16)


def upscale_array(rgb, run_tile, scale, tile=TILE, cancel=None, progress=None):
    """Увеличивает по фрагментам. Во float32 хранится только один ряд, готовое сразу уходит в uint8."""
    h, w = rgb.shape[:2]
    s = scale
    overlap = min(OVERLAP, tile // 4)
    rows, cols = (_split(side, s, _fit_tile(side, tile, overlap), overlap) for side in (h, w))
    out = np.empty((h * s, w * s, 3), np.uint8)
    carry = None  # низ предыдущего ряда, ждущий сведения со следующим
    done, total = 0, len(rows) * len(cols)
    if progress:
        progress(0, total)
    for r, (y0, y1, wy) in enumerate(rows):
        band = np.zeros(((y1 - y0) * s, w * s, 3), np.float32)
        for x0, x1, wx in cols:
            if cancel is not None and cancel.is_set():
                raise Cancelled
            band[:, x0 * s:x1 * s] += run_tile(rgb[y0:y1, x0:x1]) * wx[None, :, None]
            done += 1
            if progress:
                progress(done, total)
        band *= wy[:, None, None]
        if carry is not None:
            band[:len(carry)] += carry
        ready = (rows[r + 1][0] - y0) * s if r + 1 < len(rows) else len(band)
        carry = band[ready:].copy()
        for y in range(0, ready, 256):
            part = band[y:min(y + 256, ready)]
            out[y0 * s + y:y0 * s + y + len(part)] = np.clip(part * 255 + 0.5, 0, 255).astype(np.uint8)
    return out


def plain_picture(pic):
    """Picture -> PIL-картинка без обработки, пиксели те же."""
    im = Image.fromarray(pic.rgb)
    if pic.gray:
        im = im.convert("L")
    if pic.alpha is not None:
        im.putalpha(Image.fromarray(pic.alpha))
    return im


def upscale_picture(pic, upscaler, factor, cancel=None, progress=None):
    """Picture -> готовая PIL-картинка, увеличенная в factor раз (L, LA, RGB или RGBA)."""
    if upscaler.scale < factor:
        raise UpscaleError(f"Эта модель увеличивает только в {upscaler.scale} раза. Выберите размер {upscaler.scale}x")
    h, w = pic.rgb.shape[:2]
    size = (max(1, round(w * factor)), max(1, round(h * factor)))
    im = Image.fromarray(upscaler.upscale(pic.rgb, cancel, progress, enlarge=factor > 1))
    if pic.gray:
        im = im.convert("L")
    if im.size != size:
        im = im.resize(size, Image.LANCZOS)
    if pic.alpha is not None:
        im.putalpha(Image.fromarray(pic.alpha).resize(size, Image.LANCZOS))
    return im


# ---------- сохранение ----------

def save_image(im, icc, folder, stem, fmt, dpi=None, exif=None, quality=QUALITY):
    """Пишет во временный файл и переименовывает в свободное имя. Ничего не перезаписывает."""
    if fmt == "jpg" and "A" in im.getbands():
        base = Image.new("RGBA", im.size, "white")
        base.alpha_composite(im.convert("RGBA"))
        im = base.convert("L" if im.mode == "LA" else "RGB")
    if fmt == "webp" and im.mode in ("L", "LA"):  # в WEBP нет чёрно-белого режима
        alpha = im.getchannel("A") if im.mode == "LA" else None
        im = im.convert("L")
        if icc:
            try:
                im = _to_srgb(im, icc)
            except ImageCms.PyCMSError:
                log.warning("не удалось применить чёрно-белый профиль")
            icc = None
        im = im.convert("RGB")
        if alpha is not None:
            im.putalpha(alpha)
    options = {
        "png": {"compress_level": 4},
        "jpg": {"quality": quality, "subsampling": 0},
        "webp": {"quality": quality, "method": 4},
    }[fmt]
    if icc:
        options["icc_profile"] = icc

    if dpi:  # чтобы при печати получился нужный размер в сантиметрах
        options["dpi"] = (dpi, dpi)
    if exif is not None and (data := _exif_bytes(exif, im.size, dpi)):
        options["exif"] = data

    folder = Path(folder)
    tmp = folder / f"~upscaler-{uuid.uuid4().hex}.tmp"
    try:
        im.save(tmp, FORMATS[fmt], **options)
        n = 1
        while True:
            target = folder / (f"{stem}.{fmt}" if n == 1 else f"{stem}_{n}.{fmt}")
            try:
                os.rename(tmp, target)  # в Windows не затирает существующий файл
                return target
            except FileExistsError:
                n += 1
    finally:
        tmp.unlink(missing_ok=True)


def name_suffix(template, size, model):
    """Окончание имени файла: без знаков, которые Windows в именах не допускает."""
    title = "" if size == AS_IS else KNOWN_MODELS.get(model, Path(model).stem)
    text = template.replace("{size}", size).replace("{model}", title)
    if size == AS_IS:  # без названия модели в конце остался бы разделитель
        text = text.rstrip("_- ")
    return re.sub(r'[<>:"/\\|?*\x00-\x1f]', "", text)


def process_file(path, upscaler, model, size, fmt, out_dir=None, cancel=None, progress=None, sub="",
                 quality=QUALITY, meta="all", suffix=SUFFIX, strength=100, edits=()):
    """Один файл от начала до конца. Возвращает путь к результату.
    sub - подпапка внутри out_dir, создаётся при необходимости.
    meta - какие данные о съёмке перенести, strength - сила обработки в процентах,
    edits - удалённые объекты."""
    path = Path(path)
    plan_output(path, size, fmt)
    folder = Path(out_dir) if out_dir else path.parent
    if not folder.is_dir():
        raise UpscaleError(f"Папка для сохранения не найдена: {folder}")
    pic = load_image(path, meta, edits)
    h, w = pic.rgb.shape[:2]
    factor = output_factor(w, h, size)
    if size == AS_IS:
        im = plain_picture(pic)
        if progress:
            progress(1, 1)
    else:
        upscaler.load(model)
        upscaler.strength = strength / 100
        im = upscale_picture(pic, upscaler, factor, cancel, progress)
    if cancel is not None and cancel.is_set():
        raise Cancelled
    # до точного размера могло не хватить предела в 4x, тогда имя говорит правду
    suffix = name_suffix(suffix, "4x" if factor == MAX_SCALE else size, model)
    dpi = PRESETS[size][3] if size in PRESETS else None
    if out_dir and sub:
        folder = folder / sub
        folder.mkdir(parents=True, exist_ok=True)
    return save_image(im, pic.icc, folder, f"{path.stem}{suffix}", fmt, dpi, pic.exif, quality)


def decode_for_view(path, side, target):
    """PNG не больше side по стороне: окно само не читает HEIC и AVIF."""
    pic = load_image(path)
    im = Image.fromarray(pic.rgb)
    if pic.alpha is not None:
        im.putalpha(Image.fromarray(pic.alpha))
    im.thumbnail((side, side), Image.LANCZOS)
    im.save(target, "PNG", compress_level=1, **({"icc_profile": pic.icc} if pic.icc else {}))


def process_preview(path, upscaler, model, size, region, target, cancel=None, progress=None, edits=()):
    """Превью: увеличивает кусок (x, y, ширина, высота) и пишет PNG в target.
    Вокруг берётся запас, чтобы края превью выглядели как в полном результате."""
    pic = load_image(path, edits=edits)
    upscaler.load(model)
    upscaler.strength = 1  # силу окно показывает само, без нового расчёта
    h, w = pic.rgb.shape[:2]
    x, y, rw, rh = region
    x0, y0 = max(0, x - OVERLAP), max(0, y - OVERLAP)
    x1, y1 = min(w, x + rw + OVERLAP), min(h, y + rh + OVERLAP)
    alpha = pic.alpha[y0:y1, x0:x1] if pic.alpha is not None else None
    part = Picture(pic.rgb[y0:y1, x0:x1], alpha, pic.gray, pic.icc)
    k = output_factor(w, h, size)
    im = upscale_picture(part, upscaler, k, cancel, progress)
    left, top = round((x - x0) * k), round((y - y0) * k)
    im = im.crop((left, top, min(im.width, left + round(rw * k)), min(im.height, top + round(rh * k))))
    im.save(target, "PNG", compress_level=1, **({"icc_profile": pic.icc} if pic.icc else {}))
