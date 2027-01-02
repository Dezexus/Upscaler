"""Запуск из командной строки: python -m upscaler.cli картинка.png --size 4x"""
import argparse
import sys
import time

from . import core


def main():
    p = argparse.ArgumentParser(prog="upscaler", description="Увеличение картинок нейросетью")
    p.add_argument("paths", nargs="*", help="файлы и папки")
    p.add_argument("--model", help="имя файла модели или его часть (по умолчанию «Иллюстрация»)")
    p.add_argument("--list-models", action="store_true", help="показать модели и выйти")
    p.add_argument("--size", default="4x",
                   help=f"{core.AS_IS} (сохранить без нейросети), 1x (улучшить без увеличения), 2x, 4x, {', '.join(core.PRESETS)} или длинная сторона, например 5000px")
    p.add_argument("--format", choices=list(core.FORMATS), default="png")
    p.add_argument("--quality", type=int, default=core.QUALITY, help="качество JPG и WEBP, от 1 до 100 (по умолчанию %(default)s)")
    p.add_argument("--no-gps", dest="meta", action="store_const", const="no_gps", default="all", help="не переносить место съёмки")
    p.add_argument("--no-exif", dest="meta", action="store_const", const="none", help="не переносить никакие данные о съёмке")
    p.add_argument("--suffix", default=core.SUFFIX, help="окончание имени результата, можно {size} и {model} (по умолчанию %(default)s)")
    p.add_argument("--strength", type=int, default=100, help="сила обработки в процентах: меньше 100 - ближе к обычному увеличению")
    p.add_argument("--out", help="папка для результатов, подпапки сохраняются (по умолчанию рядом с исходником)")
    p.add_argument("--device", choices=["cuda", "cpu"], default="cuda")
    p.add_argument("--tile", type=int, help="размер фрагмента в пикселях исходника, от 64")
    args = p.parse_args()
    models = core.list_models()
    if args.list_models:
        sys.stdout.reconfigure(encoding="utf-8")
        for m in models:
            print(f"{m['scale']}x  {m['title']:20} {m['file']}")
        return
    if not args.paths:
        p.error("укажите картинки или папки")
    try:
        core.output_factor(1, 1, args.size)
    except core.UpscaleError as e:
        p.error(f"--size: {e}")
    models = [m["file"] for m in models]
    exact = [m for m in models if m == args.model]
    found = exact or [m for m in models if (args.model or "").lower() in m.lower()]
    if not found or (args.model and len(found) > 1):
        p.error(f"--model: подходит моделей: {len(found)}, нужна одна. Список: --list-models")
    if args.tile is not None and args.tile < core.MIN_TILE:
        p.error(f"--tile: не меньше {core.MIN_TILE}")

    if not 1 <= args.quality <= 100:
        p.error("--quality: от 1 до 100")
    if not 0 <= args.strength <= 100:
        p.error("--strength: от 0 до 100")

    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8")
    core.setup_logging()
    if args.device == "cuda" and args.size != core.AS_IS:
        import torch
        if not torch.cuda.is_available():
            sys.exit("Видеокарта недоступна. Медленный режим на процессоре: --device cpu")

    upscaler = core.Upscaler(args.device, args.tile)
    failed = 0
    for path, sub in core.list_images(args.paths):
        start = time.perf_counter()
        try:
            result = core.process_file(
                path, upscaler, found[0], args.size, args.format, args.out,
                progress=lambda done, total: print(f"\r{path.name}: {done}/{total}", end="", file=sys.stderr), sub=sub,
                quality=args.quality, meta=args.meta, suffix=args.suffix, strength=args.strength)
            print(f"\n{result}  ({time.perf_counter() - start:.1f} с)")
        except KeyboardInterrupt:
            sys.exit("\nОстановлено")
        except Exception as e:
            failed += 1
            core.log.exception("ошибка: %s", path)
            print(f"\nОШИБКА {path}: {core.explain_error(e)}")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
