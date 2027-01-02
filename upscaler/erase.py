"""Удаление объектов: закрашенное место заполняется тем, что вокруг него. Модель LaMa.

Правка - это кусок картинки в PNG и его место. Исходный файл не меняется: правки накладываются
на прочитанную картинку по порядку, а чтобы отменить последнюю, достаточно её не передать."""
import gc
import math

import numpy as np
from PIL import Image, ImageDraw

from . import core

CELL = 640      # столько заполняется за один проход
MARGIN = 192    # столько вокруг видит модель; при этом весь кусок - 1024
MIN_WINDOW = 512
MAX_THICK = 256  # дыру толще модель заполняет плохо, поэтому такая картинка на время уменьшается


class Eraser:
    def __init__(self, device="cuda"):
        self.device = device
        self.model = None

    def load(self):
        if self.model is not None:
            return
        import spandrel

        path = core.MODELS_DIR / core.ERASE_MODEL
        if not path.is_file():
            raise core.UpscaleError("Не найдена модель для удаления объектов. Установите программу заново в ту же папку")
        model = spandrel.ModelLoader(device="cpu").load_from_file(path)
        model.model.float()
        self.model = model.to(self.device).eval()

    def run(self, rgb, mask):
        """uint8 HWC и bool HW -> uint8 HWC. Вне маски картинка не меняется."""
        try:
            out = self._run(rgb, mask, self.device)
        except Exception as e:
            if type(e).__name__ != "OutOfMemoryError":
                raise
            out = None
        if out is None:  # вне except: иначе исключение удерживает тензоры в памяти
            core.log.warning("не хватило видеопамяти, удаляю объект на процессоре")
            self.model.to("cpu")
            gc.collect()
            try:
                out = self._run(rgb, mask, "cpu")
            finally:
                self.model.to(self.device)
        if not np.isfinite(out).all():
            raise core.UpscaleError("Модель вернула испорченный результат")
        return np.where(mask[..., None], np.clip(out * 255 + 0.5, 0, 255).astype(np.uint8), rgb)

    def _run(self, rgb, mask, device):
        import torch

        with torch.inference_mode():
            x = torch.from_numpy(np.ascontiguousarray(rgb)).to(device).permute(2, 0, 1)[None].float() / 255
            m = torch.from_numpy(np.ascontiguousarray(mask)).to(device)[None, None].float()
            return self.model(x, m)[0].permute(1, 2, 0).cpu().numpy()


def draw_stroke(width, height, points, radius):
    """След кисти -> маска bool HW. Точки - в пикселях исходника."""
    mask = Image.new("L", (width, height))
    draw = ImageDraw.Draw(mask)
    points = [(float(x), float(y)) for x, y in points]
    radius = max(float(radius), 0.5)
    if len(points) > 1:
        draw.line(points, 255, max(1, round(radius * 2)))
    for x, y in points:
        draw.ellipse((x - radius, y - radius, x + radius, y + radius), 255)
    return np.asarray(mask) > 0


def select_area(pic, points, color=None, tolerance=25, grow=0):
    """Обведённая область -> (маска bool, x, y) или None, если она вне картинки.
    С color выделяются только похожие пиксели: каждый канал отличается не больше чем на tolerance процентов.
    grow - на сколько пикселей расширить найденное, чтобы захватить сглаженные края и обводку букв."""
    height, width = pic.rgb.shape[:2]
    xs, ys = [p[0] for p in points], [p[1] for p in points]
    grow = int(grow) if color is not None else 0
    x0, y0 = max(0, math.floor(min(xs)) - grow), max(0, math.floor(min(ys)) - grow)
    x1, y1 = min(width, math.ceil(max(xs)) + grow + 1), min(height, math.ceil(max(ys)) + grow + 1)
    if x1 <= x0 or y1 <= y0:
        return None
    area = Image.new("L", (x1 - x0, y1 - y0))
    if len(points) > 1:
        ImageDraw.Draw(area).polygon([(x - x0, y - y0) for x, y in points], 255)
    mask = np.asarray(area) > 0
    if color is not None:
        limit = tolerance * 2.55
        part = pic.rgb[y0:y1, x0:x1]
        for c in range(3):
            low, high = math.ceil(max(0, color[c] - limit)), math.floor(min(255, color[c] + limit))
            mask = mask & (part[..., c] >= low) & (part[..., c] <= high)
        if pic.alpha is not None:
            mask &= pic.alpha[y0:y1, x0:x1] > 0
        mask = _grow(_grow(mask, grow, 0), grow, 1)
    return mask, x0, y0


def _grow(mask, radius, axis):
    if radius == 0:
        return mask
    count = np.cumsum(mask, axis=axis, dtype=np.int32)
    n = mask.shape[axis]
    after = np.take(count, np.minimum(np.arange(n) + radius, n - 1), axis)
    before = np.take(count, np.maximum(np.arange(n) - radius - 1, 0), axis)
    edge = np.s_[:radius + 1] if axis == 0 else np.s_[:, :radius + 1]
    before[edge] = 0
    return after > before


def preview_area(pic, target, **area):
    """Пишет выделение для просмотра: красное там, где маска. Возвращает место x, y, ширина, высота и есть ли что удалять."""
    found = select_area(pic, **area)
    if found is None or not found[0].any():
        return 0, 0, 0, 0, False
    mask, x, y = found
    h, w = mask.shape
    shown = Image.fromarray(mask.astype(np.uint8) * 255)
    shown.thumbnail((2048, 2048), Image.BOX, reducing_gap=None)
    im = Image.new("RGBA", shown.size, (255, 60, 60, 255))
    im.putalpha(shown)
    im.save(target, "PNG", compress_level=1)
    return x, y, w, h, True


def pick_color(pic, x, y):
    """Средний цвет 3x3 вокруг точки."""
    h, w = pic.rgb.shape[:2]
    x, y = min(max(int(x), 0), w - 1), min(max(int(y), 0), h - 1)
    part = pic.rgb[max(0, y - 1):y + 2, max(0, x - 1):x + 2]
    return [int(round(v)) for v in part.reshape(-1, 3).mean(0)]


def thickness(mask):
    """Примерная толщина самого широкого места маски."""
    k = max(1, math.ceil(max(mask.shape) / 512))
    h, w = (math.ceil(side / k) for side in mask.shape)
    m = np.zeros((h + 2, w + 2), bool)
    m[1:-1, 1:-1] = np.asarray(Image.fromarray(mask.astype(np.uint8) * 255).reduce(k)) > 0
    steps = 0
    while m.any():
        m[1:-1, 1:-1] &= m[:-2, 1:-1] & m[2:, 1:-1] & m[1:-1, :-2] & m[1:-1, 2:]
        steps += 1
    return steps * 2 * k


def _bounds(mask):
    ys, xs = np.flatnonzero(mask.any(1)), np.flatnonzero(mask.any(0))
    return ys[0], ys[-1] + 1, xs[0], xs[-1] + 1


def _around(start, end, margin, least, size):
    """Отрезок с запасом по краям, не короче least, внутри [0, size)."""
    margin = max(margin, math.ceil((least - (end - start)) / 2))
    start, end = start - margin, end + margin
    if start < 0:
        start, end = 0, end - start
    if end > size:
        start, end = start - (end - size), size
    return max(0, start), end


def fill(rgb, mask, run):
    """Заполняет маску по кускам. Следующий кусок видит уже заполненное, поэтому швов нет."""
    rgb, left = rgb.copy(), mask.copy()
    y0, y1, x0, x1 = _bounds(mask)
    rows, cols = (np.linspace(a, b, math.ceil((b - a) / CELL) + 1).astype(int) for a, b in ((y0, y1), (x0, x1)))
    for top, bottom in zip(rows, rows[1:]):
        for start, end in zip(cols, cols[1:]):
            cell = left[top:bottom, start:end]
            if not cell.any():
                continue
            wy0, wy1 = _around(top, bottom, MARGIN, MIN_WINDOW, rgb.shape[0])
            wx0, wx1 = _around(start, end, MARGIN, MIN_WINDOW, rgb.shape[1])
            out = run(rgb[wy0:wy1, wx0:wx1], left[wy0:wy1, wx0:wx1])
            rgb[top:bottom, start:end] = out[top - wy0:bottom - wy0, start - wx0:end - wx0]
            left[top:bottom, start:end] = False
    return rgb


def erase(rgb, mask, run):
    """Возвращает изменённый кусок и его место: (кусок, x, y)."""
    if mask.all():
        raise core.UpscaleError("Закрашена вся картинка: не из чего восстановить фон")
    y0, y1, x0, x1 = _bounds(mask)
    k = min(1, MAX_THICK / thickness(mask[y0:y1, x0:x1]))
    margin, least = math.ceil(MARGIN / k), math.ceil(MIN_WINDOW / k)
    ry0, ry1 = _around(y0, y1, margin, least, rgb.shape[0])
    rx0, rx1 = _around(x0, x1, margin, least, rgb.shape[1])
    part, hole = rgb[ry0:ry1, rx0:rx1], mask[ry0:ry1, rx0:rx1]
    if k < 1:
        h, w = hole.shape
        size = max(1, round(w * k)), max(1, round(h * k))
        # маска при уменьшении только растёт, чтобы объект не просочился по краям
        small_hole = np.asarray(Image.fromarray(hole.astype(np.uint8) * 255).resize(size, Image.BOX)) > 0
        if small_hole.all():
            raise core.UpscaleError("Закрашена почти вся картинка: не из чего восстановить фон")
        small = fill(np.asarray(Image.fromarray(part).resize(size, Image.BOX)), small_hole, run)
        big = np.asarray(Image.fromarray(small).resize((w, h), Image.BICUBIC))
        part = np.where(hole[..., None], big, part)
    else:
        part = fill(part, hole, run)
    return part[y0 - ry0:y1 - ry0, x0 - rx0:x1 - rx0], int(x0), int(y0)


def process_erase(path, eraser, strokes, target, edits=(), areas=()):
    """Убирает закрашенное с картинки, где уже сделаны правки edits. strokes - мазки {"points", "radius"},
    areas - области, см. select_area.
    Пишет изменённый кусок в target и возвращает его место: x, y, ширина, высота."""
    pic = core.load_image(path, "none", edits)
    h, w = pic.rgb.shape[:2]
    mask = np.zeros((h, w), bool)
    for s in strokes:
        mask |= draw_stroke(w, h, s["points"], s["radius"])
    for a in areas:
        if (found := select_area(pic, **a)) is not None:
            part, x, y = found
            mask[y:y + part.shape[0], x:x + part.shape[1]] |= part
    if not mask.any():
        raise core.UpscaleError("Удалять нечего: выделение пустое или за пределами картинки")
    eraser.load()
    part, x, y = erase(pic.rgb, mask, eraser.run)
    im = Image.fromarray(part)
    if pic.gray:
        im = im.convert("L")
    if pic.alpha is not None:  # иначе на прозрачном фоне остался бы силуэт
        alpha, _, _ = erase(np.repeat(pic.alpha[..., None], 3, axis=2), mask, eraser.run)
        im.putalpha(Image.fromarray(alpha[..., 0]))
    im.save(target, "PNG", compress_level=1, **({"icc_profile": pic.icc} if pic.icc else {}))
    return x, y, im.width, im.height
