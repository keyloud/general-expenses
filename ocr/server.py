import argparse
import base64
import io
import json
import logging
import os
import re
import statistics
import threading
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

# Храним загруженные модели рядом с окружением проекта.
os.environ.setdefault(
    "PADDLE_PDX_CACHE_HOME", str(Path(__file__).resolve().parents[1] / ".local" / "ocr-models")
)
os.environ.setdefault("PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK", "True")

import numpy as np
from paddleocr import PaddleOCR
from PIL import Image, ImageOps, UnidentifiedImageError
from pillow_heif import register_heif_opener

MAX_PHOTO_BYTES = 4 * 1024 * 1024
MAX_PHOTO_PIXELS = 24_000_000
MAX_IMAGE_SIDE = 3200
FORMAT_NAMES = {"JPEG", "PNG", "HEIF"}
register_heif_opener()
Image.MAX_IMAGE_PIXELS = MAX_PHOTO_PIXELS


def read_image(photo):
    with Image.open(io.BytesIO(photo), formats=list(FORMAT_NAMES)) as original:
        if original.width * original.height > MAX_PHOTO_PIXELS:
            raise ValueError("Image too large")
        image = ImageOps.exif_transpose(original).convert("RGB")
        image.thumbnail((MAX_IMAGE_SIDE, MAX_IMAGE_SIDE))
        # Paddle здесь получает массив каналов BGR, как при чтении через OpenCV.
        return np.array(image)[:, :, ::-1].copy()


def qr_image(image):
    # Отдаём ограниченное полутоновое изображение для локального декодера ZXing.
    grayscale = Image.fromarray(image[:, :, ::-1]).convert("L")
    grayscale.thumbnail((1600, 1600))
    return {
        "width": grayscale.width,
        "height": grayscale.height,
        "compressedGray": base64.b64encode(zlib.compress(grayscale.tobytes())).decode("ascii"),
    }


def text_lines(result, x=0, y=0):
    return [
        {"text": text, "confidence": float(score),
         "points": [[int(px) + x, int(py) + y] for px, py in polygon]}
        for text, score, polygon in zip(
            result["rec_texts"], result["rec_scores"], result["rec_polys"], strict=True
        )
        if text.strip()
    ]


FISCAL_HEADING = re.compile(r"^кассовый\s+чек\b", re.I)
FISCAL_TOTAL = re.compile(r"^итого?(?:\s*[:=]?\s*[\d .,]+)?$", re.I)
ORIGINAL_PRICE = re.compile(r"^цена\s+(?:без|до)\s+скидки\s*:", re.I)
ITEM_FORMULA = re.compile(r"^\d+[.,]\d{2}\s*[xх×*]\s*\d+(?:[.,]\d+)?", re.I)
ITEM_AMOUNT = re.compile(r"^[hн]?\s*=\s*\d", re.I)


def line_y(line):
    return statistics.mean(point[1] for point in line["points"])


def fiscal_items_crop(image, lines, model):
    headings = [line for line in lines if FISCAL_HEADING.match(line["text"].strip())]
    if len(headings) != 1:
        return lines
    heading = headings[0]
    total = min(
        (line for line in lines if line_y(line) > line_y(heading) and FISCAL_TOTAL.fullmatch(line["text"].strip())),
        key=line_y, default=None,
    )
    if total is None:
        return lines

    body = [line for line in lines if line_y(heading) < line_y(line) < line_y(total)]
    prices = [line for line in body if ORIGINAL_PRICE.match(line["text"].strip())]
    amounts = [line for line in body if ITEM_AMOUNT.match(line["text"].strip())]
    formula_count = sum(ITEM_FORMULA.match(line["text"].strip()) is not None for line in body)
    if len(prices) < 2 or len(amounts) < 2 or formula_count < 2:
        return lines

    height = statistics.median(max(y for _, y in line["points"]) - min(y for _, y in line["points"])
                               for line in prices)
    left = max(0, int(statistics.median(min(x for x, _ in line["points"]) for line in prices) - 0.65 * height))
    right = min(image.shape[1], int(max(x for line in amounts for x, _ in line["points"]) + 0.4 * height))
    top = max(0, int(min(y for _, y in heading["points"]) - 0.75 * height))
    bottom = min(image.shape[0], int(max(y for _, y in total["points"]) + 0.3 * height))
    if not height * 7 <= right - left <= image.shape[1] * 0.8 or bottom - top < height * 6:
        return lines

    # Заново читаем узкую кассовую часть, сохраняя координаты исходного снимка.
    cropped = model.predict(image[top:bottom, left:right].copy(), use_doc_orientation_classify=False)[0]
    inside = [line for line in text_lines(cropped, left, top) if line_y(heading) + height * 0.3
              < line_y(line) < line_y(total) - height * 0.55]
    if sum(ITEM_FORMULA.match(line["text"].strip()) is not None for line in inside) < formula_count:
        return lines
    return [line for line in lines if line_y(line) <= line_y(heading) + height * 0.3
            or line_y(line) >= line_y(total) - height * 0.55] + inside


class OcrServer(ThreadingHTTPServer):
    def __init__(self, port, model):
        super().__init__(("127.0.0.1", port), OcrHandler)
        self.model = model
        self.slot = threading.BoundedSemaphore(1)


class OcrHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/health":
            self.send_json(200, {"status": "ready", "engine": "paddleocr"})
        else:
            self.send_json(404, {})

    def do_POST(self):
        if self.path != "/recognize":
            self.send_json(404, {})
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            length = 0
        if not 12 <= length <= MAX_PHOTO_BYTES:
            self.send_json(400, {})
            return
        # Один экземпляр модели обрабатывает один снимок за раз. Так параллельные
        # загрузки не расходуют всю память сервера и не смешивают результаты.
        if not self.server.slot.acquire(blocking=False):
            self.send_json(429, {})
            return
        try:
            self.connection.settimeout(10)
            photo = self.rfile.read(length)
            if len(photo) != length:
                self.send_json(400, {})
                return
            image = read_image(photo)
            result = self.server.model.predict(image)[0]
            lines = text_lines(result)
            if result.get("doc_preprocessor_res", {}).get("angle", 0) == 0:
                try:
                    lines = fiscal_items_crop(image, lines, self.server.model)
                except Exception:
                    logging.warning("Keeping original OCR after fiscal crop failed.")
            reply = {"lines": lines}
            if self.headers.get("X-Receipt-QR") == "1":
                reply["qrImage"] = qr_image(image)
            self.send_json(200, reply)
        except (UnidentifiedImageError, OSError, ValueError, Image.DecompressionBombError):
            self.send_json(422, {})
        except Exception:
            logging.error("PaddleOCR failed during recognition.")
            self.send_json(500, {})
        finally:
            self.server.slot.release()

    def send_json(self, status, value):
        body = json.dumps(value, ensure_ascii=False, allow_nan=False).encode("utf-8")
        try:
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except OSError:
            # Владелец мог закрыть экран импорта, пока модель обрабатывала фото.
            pass


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Локальное распознавание фото чеков")
    parser.add_argument("--port", type=int, default=8765)
    args = parser.parse_args()
    model = PaddleOCR(
        device="cpu",
        text_detection_model_name="PP-OCRv5_mobile_det",
        text_recognition_model_name="eslav_PP-OCRv5_mobile_rec",
        use_doc_orientation_classify=True,
        use_doc_unwarping=False,
        use_textline_orientation=False,
        text_det_limit_side_len=1280,
        text_det_limit_type="min",
        cpu_threads=3,
        enable_mkldnn=False,
    )
    with OcrServer(args.port, model) as server:
        print(f"PaddleOCR is ready at http://127.0.0.1:{args.port}", flush=True)
        server.serve_forever()
