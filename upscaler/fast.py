"""Ускорение моделей без изменения результата.

В spandrel внимание считается по шагам (произведение, сдвиг, softmax, произведение), и каждый шаг
занимает сотни мегабайт видеопамяти. Здесь то же самое считает одна функция PyTorch.
Маски сдвинутых окон вычисляются один раз для каждого размера, а не в каждом слое."""
import types

import torch
import torch.nn.functional as F
from spandrel.architectures.ATD.__arch import atd_arch
from spandrel.architectures.DAT.__arch import DAT as dat_arch
from spandrel.architectures.DRCT.__arch import drct_arch
from spandrel.architectures.HAT.__arch import HAT as hat_arch


half = True  # внимание на видеокарте в FP16; выключается, если модель на нём даёт NaN


def _heads(x, parts, heads):
    """окна x пиксели x (parts * каналы) -> parts штук: окна x головы x пиксели x ширина.
    Быстрое внимание есть только для ширины, кратной 8, а у этих моделей она 30 или 35: дополняем нулями.
    На результат это не влияет, потому что scale всегда передаётся явно."""
    b, n, c = x.shape
    x = x.view(b, n, parts, heads, c // parts // heads)
    if half and x.is_cuda:
        x = x.half()
    x = F.pad(x, (0, -x.shape[-1] % 8))
    return x.permute(2, 0, 3, 1, 4).unbind(0)


def _join(x, channels, like):
    """окна x головы x пиксели x ширина -> окна x пиксели x каналы, без дополнения."""
    b, heads, n, _ = x.shape
    return x.transpose(1, 2)[..., :channels // heads].reshape(b, n, channels).to(like.dtype)


def _bias(attn, index, rows, cols):
    """Поправка за взаимное положение пикселей: 1 x головы x rows x cols. Считается один раз."""
    dat = isinstance(attn, dat_arch.Spatial_Attention)  # здесь таблицу вычисляет маленькая сеть
    table = attn.rpe_biases if dat else attn.relative_position_bias_table
    cached = getattr(attn, "_fast_bias", None)
    if cached is None or cached.device != table.device or cached.dtype != table.dtype:
        if dat:
            table = attn.pos(table)
        cached = table[index.view(-1)].view(rows, cols, -1).permute(2, 0, 1).unsqueeze(0).contiguous()
        attn._fast_bias = cached
    return cached


def _window_attention(attn, qkv, index, mask):
    q, k, v = _heads(qkv, 3, attn.num_heads)
    n = q.shape[2]
    bias = _bias(attn, index, n, n).to(q.dtype)
    x = F.scaled_dot_product_attention(q, k, v, attn_mask=bias, scale=attn.scale)
    if mask is not None:
        # маска действует только на окна у двух краёв; полная маска на все окна заняла бы около гигабайта
        rows = getattr(mask, "_fast_rows", None)
        if rows is None:
            rows = mask.flatten(1).any(1).nonzero()[:, 0]
        if len(rows):
            m = mask[rows].unsqueeze(1).to(q.dtype) + bias
            every = torch.cat([rows + i for i in range(0, len(q), len(mask))])  # одинаково для всех картинок пакета
            m = m.repeat(len(q) // len(mask), 1, 1, 1)
            x[every] = F.scaled_dot_product_attention(q[every], k[every], v[every], attn_mask=m, scale=attn.scale)
    return _join(x, qkv.shape[-1] // 3, qkv)


def _hat_window(self, x, rpi, mask=None):
    return self.proj(_window_attention(self, self.qkv(x), rpi, mask))


def _drct_window(self, x, mask=None):
    return self.proj(_window_attention(self, self.qkv(x), self.relative_position_index, mask))


def _atd_window(self, qkv, rpi, mask=None):
    return self.proj(_window_attention(self, qkv, rpi, mask))


def _hat_overlap(self, x, x_size, rpi):
    h, w = x_size
    b, _, c = x.shape
    ws, ow, heads = self.window_size, self.overlap_win_size, self.num_heads
    shortcut = x
    qkv = self.qkv(self.norm1(x).view(b, h, w, c))
    q, = _heads(hat_arch.window_partition(qkv[..., :c], ws).view(-1, ws * ws, c), 1, heads)
    kv = self.unfold(qkv[..., c:].permute(0, 3, 1, 2))  # b, 2c*ow*ow, окна
    k, v = _heads(kv.view(b, 2 * c, ow * ow, -1).permute(0, 3, 2, 1).reshape(-1, ow * ow, 2 * c), 2, heads)
    x = F.scaled_dot_product_attention(q, k, v, attn_mask=_bias(self, rpi, ws * ws, ow * ow).to(q.dtype), scale=self.scale)
    x = hat_arch.window_reverse(_join(x, c, qkv).view(-1, ws, ws, c), ws, h, w).view(b, h * w, c)
    x = self.proj(x) + shortcut
    return x + self.mlp(self.norm2(x))


def _dat_spatial(self, qkv, H, W, mask=None):
    _, b, _, c = qkv.shape
    x = qkv.permute(1, 0, 3, 2).reshape(b, 3 * c, H, W)
    x = _window_attention(self, dat_arch.img2windows(x, self.H_sp, self.W_sp), self.relative_position_index, mask)
    return dat_arch.windows2img(x, self.H_sp, self.W_sp, H, W)


def _atd_category(self, qkv, sim, x_size):
    b, n, c3 = qkv.shape
    size = min(n, self.category_size)
    groups = (n + size - 1) // size
    order = torch.sort(torch.argmax(sim, dim=-1), dim=-1, stable=False)[1]
    back = atd_arch.index_reverse(order)
    x = atd_arch.feature_shuffle(qkv, order)
    pad = groups * size - n
    x = torch.cat((x, torch.flip(x[:, n - pad:n], dims=[1])), dim=1)
    q, k, v = _heads(x.reshape(b * groups, size, c3), 3, self.num_heads)
    scale = self.logit_scale.clamp(max=4.605170185988092).exp()  # ln 100
    # scale отдельным числом: q * scale в FP16 могло бы переполниться
    y = F.scaled_dot_product_attention(q, k, v, scale=scale.item())
    y = _join(y, c3 // 3, qkv).view(b, n + pad, c3 // 3)[:, :n]
    return self.proj(atd_arch.feature_shuffle(y, back))


def _cached_mask(module):
    original, cache = module.calculate_mask, {}

    def calculate_mask(x_size):
        key = tuple(x_size)
        if key not in cache:
            if len(cache) > 8:
                cache.clear()
            mask = original(x_size).to(next(module.parameters()).device)
            mask._fast_rows = mask.flatten(1).any(1).nonzero()[:, 0]
            cache[key] = mask
        return cache[key]

    return calculate_mask


def _cached_dat_masks(module):
    original, cache = module.calculate_mask, {}

    def calculate_mask(H, W):
        if (H, W) not in cache:
            if len(cache) > 8:
                cache.clear()
            masks = [m.to(module.proj.weight.device) for m in original(H, W)]
            for m in masks:
                m._fast_rows = m.flatten(1).any(1).nonzero()[:, 0]
            cache[H, W] = masks
        return cache[H, W]

    return calculate_mask


FORWARDS = {
    dat_arch.Spatial_Attention: _dat_spatial,
    hat_arch.WindowAttention: _hat_window,
    hat_arch.OCAB: _hat_overlap,
    drct_arch.WindowAttention: _drct_window,
    atd_arch.WindowAttention: _atd_window,
    atd_arch.AC_MSA: _atd_category,
}


def accelerate(model):
    """Подменяет медленные части известных архитектур. Остальные модели не трогает."""
    shared = {}  # у слоёв DRCT и DAT с одинаковым сдвигом маска одна и та же
    for m in model.modules():
        if type(m) in FORWARDS:
            m.forward = types.MethodType(FORWARDS[type(m)], m)
        if isinstance(m, (hat_arch.HAT, atd_arch.ATD)):
            m.calculate_mask = _cached_mask(m)
        elif isinstance(m, dat_arch.Adaptive_Spatial_Attention):
            key = "DAT", tuple(m.split_size), tuple(m.shift_size)
            m.calculate_mask = shared.setdefault(key, _cached_dat_masks(m))
        elif isinstance(m, drct_arch.SwinTransformerBlock):
            key = m.window_size, m.shift_size
            m.calculate_mask = shared.setdefault(key, _cached_mask(m))
    return model
