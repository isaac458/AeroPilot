"""On-demand in-memory Windows OCR fallback using Windows.Media.Ocr."""
import atexit
import base64
from io import BytesIO
import json
import logging
import os
import subprocess
import threading

log = logging.getLogger(__name__)

_PS_OCR_WORKER = r"""
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.Runtime.WindowsRuntime
[Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime] | Out-Null
[Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime] | Out-Null
[Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime] | Out-Null

$asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -like 'IAsyncOperation*'
})[0]
function Await-Op($op, $type) {
    $t = $asTask.MakeGenericMethod($type).Invoke($null, @($op))
    $t.Wait()
    return $t.Result
}

$engines = @()
foreach ($tag in @('ar-SA', 'en-US')) {
    try {
        $lang = [Windows.Globalization.Language]::new($tag)
        if ([Windows.Media.Ocr.OcrEngine]::IsLanguageSupported($lang)) {
            $e = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
            if ($e) { $engines += $e }
        }
    } catch {}
}
if ($engines.Count -eq 0) {
    $fallback = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    if ($fallback) { $engines += $fallback }
}
[Console]::Out.WriteLine('{"ready":true}')
[Console]::Out.Flush()

while ($null -ne ($line = [Console]::In.ReadLine())) {
    if (-not $line) { continue }
    try {
        $req = $line | ConvertFrom-Json
        $bytes = [Convert]::FromBase64String([string]$req.png_b64)
        $ms = New-Object System.IO.MemoryStream (,$bytes)
        $ras = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($ms)
        $decoder = Await-Op ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($ras)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $sbmp = Await-Op ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        $results = @()
        $seen = New-Object 'System.Collections.Generic.HashSet[string]'
        foreach ($engine in $engines) {
            $res = Await-Op ($engine.RecognizeAsync($sbmp)) ([Windows.Media.Ocr.OcrResult])
            foreach ($ocrLine in $res.Lines) {
                $txt = ([string]$ocrLine.Text).Trim()
                if (-not $txt) { continue }
                $words = @($ocrLine.Words)
                if ($words.Count -eq 0) { continue }
                $minX = [double]::PositiveInfinity
                $minY = [double]::PositiveInfinity
                $maxX = 0.0
                $maxY = 0.0
                foreach ($w in $words) {
                    $r = $w.BoundingRect
                    if ($r.X -lt $minX) { $minX = $r.X }
                    if ($r.Y -lt $minY) { $minY = $r.Y }
                    if (($r.X + $r.Width) -gt $maxX) { $maxX = $r.X + $r.Width }
                    if (($r.Y + $r.Height) -gt $maxY) { $maxY = $r.Y + $r.Height }
                }
                if ($maxX -le $minX -or $maxY -le $minY) { continue }
                $key = ($txt.ToLowerInvariant() + ':' + [int]($minX / 8) + ':' + [int]($minY / 8))
                if ($seen.Add($key)) {
                    $results += @{
                        text = $txt
                        rect = @([int][Math]::Round($minX), [int][Math]::Round($minY), [int][Math]::Round($maxX), [int][Math]::Round($maxY))
                    }
                }
            }
        }
        $ms.Dispose()
        $json = ConvertTo-Json -InputObject @($results) -Compress
        if (-not $json) { $json = '[]' }
        [Console]::Out.WriteLine($json)
    } catch {
        [Console]::Out.WriteLine('[]')
    }
    [Console]::Out.Flush()
}
"""


class LocalOcrWorker:
    """Lazy, thread-safe WinRT OCR subprocess keeping screenshots in memory."""

    def __init__(self):
        self._lock = threading.RLock()
        self._proc = None
        self._disabled = os.name != "nt"

    def _close_locked(self):
        proc, self._proc = self._proc, None
        if proc is not None:
            for stream in (getattr(proc, "stdin", None), getattr(proc, "stdout", None)):
                try:
                    if stream is not None:
                        stream.close()
                except Exception:
                    pass
            try:
                proc.terminate()
            except Exception:
                pass
            try:
                proc.kill()
            except Exception:
                pass

    def _ensure_started(self):
        if self._disabled:
            return None
        if self._proc is not None and self._proc.poll() is None:
            return self._proc
        encoded = base64.b64encode(_PS_OCR_WORKER.encode("utf-16-le")).decode("ascii")
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        try:
            proc = subprocess.Popen(
                ["powershell", "-NoProfile", "-EncodedCommand", encoded],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                text=True,
                encoding="utf-8",
                errors="replace",
                bufsize=1,
                creationflags=flags,
            )
            ready = proc.stdout.readline() if proc.stdout else ""
            if '"ready":true' not in ready:
                proc.kill()
                self._disabled = True
                return None
            self._proc = proc
            return proc
        except Exception as exc:
            log.info("ocr_worker_unavailable reason=%s", type(exc).__name__)
            self._disabled = True
            return None

    def recognize(self, image, bounds, limit=30):
        if image is None or bounds is None or bounds.width <= 1 or bounds.height <= 1:
            return []
        buf = BytesIO()
        image.save(buf, "PNG", optimize=False)
        png_b64 = base64.b64encode(buf.getvalue()).decode("ascii")
        with self._lock:
            proc = self._ensure_started()
            if proc is None or proc.stdin is None or proc.stdout is None:
                return []
            timed_out = threading.Event()

            def _watchdog(target_proc=proc):
                timed_out.set()
                try:
                    target_proc.kill()
                except Exception:
                    pass

            timer = threading.Timer(4.0, _watchdog)
            timer.daemon = True
            timer.start()
            try:
                proc.stdin.write(json.dumps({"png_b64": png_b64}) + "\n")
                proc.stdin.flush()
                raw = proc.stdout.readline()
                if timed_out.is_set():
                    log.info("ocr_worker_timeout action=restarting")
                    self._close_locked()
                    return []
            except Exception as exc:
                log.info("ocr_worker_error reason=%s", type(exc).__name__)
                self._close_locked()
                return []
            finally:
                timer.cancel()
        try:
            parsed = json.loads(raw or "[]")
        except ValueError:
            return []
        if isinstance(parsed, dict):
            parsed = [parsed]
        sx = bounds.width / max(1, image.width)
        sy = bounds.height / max(1, image.height)
        items = []
        for entry in parsed:
            if not isinstance(entry, dict):
                continue
            text = str(entry.get("text", "")).strip()[:100]
            rect = entry.get("rect")
            if not text or not isinstance(rect, list) or len(rect) != 4:
                continue
            l = round(bounds.left + rect[0] * sx)
            t = round(bounds.top + rect[1] * sy)
            r = round(bounds.left + rect[2] * sx)
            b = round(bounds.top + rect[3] * sy)
            items.append({
                "id": 0,
                "name": text,
                "type": "OCRText",
                "x": (l + r) // 2,
                "y": (t + b) // 2,
                "rect": (l, t, r, b),
                "enabled": True,
                "focused": False,
                "source": "ocr",
            })
            if len(items) >= limit:
                break
        return items

    def close(self):
        with self._lock:
            self._close_locked()


_WORKER = LocalOcrWorker()
atexit.register(_WORKER.close)


def ocr_elements(image, bounds, limit=30):
    """Extract on-screen text items + screen coordinates via Windows OCR."""
    return _WORKER.recognize(image, bounds, limit=limit)


def warm_ocr_worker():
    """Pre-start the PowerShell WinRT OCR subprocess in the background."""
    with _WORKER._lock:
        _WORKER._ensure_started()


def close_ocr_worker():
    _WORKER.close()
