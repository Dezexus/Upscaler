"""Мост для окна: команды JSON по строке в stdin, события JSON по строке в stdout."""
import json
import os
import queue
import sys
import threading
from concurrent.futures import ThreadPoolExecutor

from . import core, erase

_lock = threading.Lock()
_out = None


def send(event, **data):
    with _lock:
        try:
            _out.write(json.dumps({"event": event, **data}, ensure_ascii=False) + "\n")
            _out.flush()
        except OSError:
            pass  # окно закрылось; работу прервёт конец stdin


def probe(paths):
    items = []
    for path, sub in core.list_images(paths):
        try:
            w, h = core.read_size(path)
            items.append({"path": str(path), "sub": sub, "width": w, "height": h, "error": None})
        except Exception as e:
            core.log.warning("не открывается %s: %r", path, e)
            items.append({"path": str(path), "sub": sub, "width": 0, "height": 0, "error": core.explain_error(e)})
    send("probed", items=items)


def decode(cmd):
    error = None
    try:
        core.decode_for_view(cmd["path"], cmd["side"], cmd["target"])
    except Exception as e:
        core.log.warning("не показывается %s: %r", cmd["path"], e)
        error = core.explain_error(e)
    send("decoded", key=cmd["key"], error=error)


_picture = (None, None)  # последняя картинка: допуск меняют ползунком, и читать её каждый раз долго


def cached_picture(cmd):
    global _picture
    key = cmd["path"], os.stat(cmd["path"]).st_mtime_ns, tuple(e["file"] for e in cmd["edits"])
    if _picture[0] != key:
        _picture = None, None  # сначала освободить память
        _picture = key, core.load_image(cmd["path"], "none", cmd["edits"])
    return _picture[1]


def show_area(cmd):
    try:
        x, y, w, h, found = erase.preview_area(cached_picture(cmd), cmd["target"], **cmd["area"])
        send("area", key=cmd["key"], x=x, y=y, width=w, height=h, found=found, error=None)
    except Exception as e:
        core.log.exception("область не выделена: %s", cmd["path"])
        send("area", key=cmd["key"], x=0, y=0, width=0, height=0, found=False, error=core.explain_error(e))


def pick(cmd):
    try:
        send("picked", color=erase.pick_color(cached_picture(cmd), *cmd["point"]))
    except Exception:
        core.log.exception("цвет не взят: %s", cmd["path"])


def send_models(added=None):
    send("models", items=core.list_models(), added=added,
         presets=[{"key": k, "title": t, "long": long, "short": short} for k, (t, long, short, _) in core.PRESETS.items()])


def run_add_model(cmd):
    try:
        send_models(core.add_model(cmd["path"]))
    except Exception as e:
        core.log.exception("модель не добавлена: %s", cmd["path"])
        send("model_error", message=core.explain_error(e))


def run_queue(cmd, upscaler, cancel):
    for item in cmd["items"]:
        if cancel.is_set():
            break
        fid = item["id"]
        send("file_start", id=fid)
        try:
            result = core.process_file(
                item["path"], upscaler, cmd["model"], cmd["size"], cmd["format"], cmd.get("out"), cancel,
                lambda done, total: send("progress", id=fid, done=done, total=total), item.get("sub") or "",
                cmd["quality"] or core.QUALITY, cmd["meta"], cmd["suffix"], cmd["strength"],
                item.get("edits") or ())
            send("file_done", id=fid, path=str(result))
        except core.Cancelled:
            send("file_cancelled", id=fid)
            break
        except Exception as e:
            core.log.exception("ошибка: %s", item["path"])
            send("file_error", id=fid, message=core.explain_error(e))
    send("finished", stopped=cancel.is_set())


def run_preview(cmd, upscaler, cancel):
    try:
        core.process_preview(cmd["path"], upscaler, cmd["model"], cmd["size"],
                             cmd["region"], cmd["target"], cancel,
                             lambda done, total: send("preview_progress", key=cmd["key"], done=done, total=total),
                             cmd.get("edits") or ())
        send("preview_done", key=cmd["key"])
    except core.Cancelled:
        send("preview_error", key=cmd["key"], message=None)
    except Exception as e:
        core.log.exception("ошибка превью: %s", cmd["path"])
        send("preview_error", key=cmd["key"], message=core.explain_error(e))


def run_erase(cmd, upscaler, eraser):
    try:
        if upscaler.device == "cuda":
            upscaler.limit_vram()
        x, y, w, h = erase.process_erase(cmd["path"], eraser, cmd["strokes"], cmd["target"], cmd["edits"], cmd["areas"])
        send("erased", key=cmd["key"], x=x, y=y, width=w, height=h, error=None)
    except Exception as e:
        core.log.exception("объект не удалён: %s", cmd["path"])
        send("erased", key=cmd["key"], x=0, y=0, width=0, height=0, error=core.explain_error(e))


def run_warm(cmd, upscaler):
    """Пока пользователь выбирает картинки, читает с диска модель и библиотеки видеокарты:
    иначе на это уходит первая обработка, а с жёсткого диска это десятки секунд."""
    try:
        import numpy as np
        upscaler.load(cmd["model"])
        upscaler.run_tile(np.zeros((core.MIN_TILE, core.MIN_TILE, 3), np.uint8))
    except Exception:
        core.log.exception("прогрев не удался: %s", cmd["model"])


def main():
    global _out
    # stdout только для протокола: случайный print библиотеки его бы сломал
    _out = os.fdopen(os.dup(sys.stdout.fileno()), "w", encoding="utf-8", newline="\n")
    sys.stdout = sys.stderr = open(os.devnull, "w", encoding="utf-8")
    core.setup_logging()

    commands = queue.Queue()
    cancel = threading.Event()
    viewer = ThreadPoolExecutor(1)  # картинки для просмотра, не мешая «Стоп» и обработке

    def read_commands():
        # список файлов и «Стоп» обслуживаются сразу, даже во время обработки
        for line in sys.stdin.buffer:
            try:
                cmd = json.loads(line)
                if cmd["cmd"] == "stop":
                    cancel.set()
                elif cmd["cmd"] == "probe":
                    probe(cmd["paths"])
                elif cmd["cmd"] == "decode":
                    viewer.submit(decode, cmd)
                elif cmd["cmd"] == "area":
                    viewer.submit(show_area, cmd)
                elif cmd["cmd"] == "pick":
                    viewer.submit(pick, cmd)
                else:
                    cancel.clear()
                    commands.put(cmd)
            except Exception:
                core.log.exception("ошибка команды")
        # окно закрылось: прерываем работу и выходим сами, чтобы убрать временный файл
        cancel.set()
        viewer.shutdown(wait=False, cancel_futures=True)
        commands.put(None)

    send_models()
    threading.Thread(target=read_commands, daemon=True).start()

    try:
        import torch
        cuda = torch.cuda.is_available()
        send("ready", cuda=cuda, gpu=torch.cuda.get_device_name() if cuda else None)
    except Exception:
        core.log.exception("PyTorch не загрузился")
        send("fatal", message="Не удалось загрузить PyTorch. Подробности в upscaler.log")
        return

    upscaler = eraser = None
    while True:
        cmd = commands.get()
        if cmd is None:
            return
        if cmd["cmd"] == "add_model":
            run_add_model(cmd)
            continue
        if cmd["cmd"] == "models":  # окно удалило файл модели
            if upscaler and upscaler.name and not (core.MODELS_DIR / upscaler.name).exists():
                upscaler = None  # иначе под тем же именем потом работала бы старая модель
            send_models()
            continue
        if upscaler is None or upscaler.device != cmd["device"]:
            upscaler = core.Upscaler(cmd["device"])
        if cmd["cmd"] == "erase":
            if eraser is None or eraser.device != cmd["device"]:
                eraser = erase.Eraser(cmd["device"])
            run_erase(cmd, upscaler, eraser)
            continue
        if cmd["cmd"] == "warm":
            run_warm(cmd, upscaler)
            continue
        (run_preview if cmd["cmd"] == "preview" else run_queue)(cmd, upscaler, cancel)


if __name__ == "__main__":
    main()
