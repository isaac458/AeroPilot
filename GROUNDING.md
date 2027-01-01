# Grounding: UIA → OCR → verified vision

Click targets are resolved by `src/AeroPilot/Grounding.cs`, strongest
evidence first, never by guessing. Wired into:

- **DirectExecutor `click_label`** — UIA, then OCR (no vision coords on
  this lane, so a miss/ambiguity refuses with the reason).
- **DeepAgent `click` / `double` / `right`** — UIA, then OCR, then
  vision coordinates with pre-click verification. A refused click
  returns `false`; the model re-plans from a fresh screenshot + UIA.
  Label/element-id clicks carry unset `0,0` coords (see Gates) and are
  not treated as vision coordinates.

## Target framework

`src/AeroPilot` now targets **`net6.0-windows10.0.19041.0`** (was
`net6.0-windows`). The platform version unlocks the built-in WinRT
projection (`Windows.Media.Ocr`) with no Windows App SDK dependency.
Compatibility checked against NuGet metadata:

| Piece | Asset used | Compatible? |
|---|---|---|
| WinForms + WPF (`UseWindowsForms`/`UseWPF`) | WindowsDesktop ref pack | Yes — platform-versioned TFM is a supported WindowsDesktop shape |
| Microsoft.Web.WebView2 1.0.2903.40 | netcoreapp3.0 / net462 libs + buildTransitive | Yes — consumed from net6.0-windows today, unchanged |
| NAudio 2.2.1 | `net6.0-windows7.0` | Yes — lower platform version of same family |
| **FlaUI.UIA3 5.0.0** (new) | `net6.0-windows7.0` (+ FlaUI.Core 5.0.0, Interop.UIAutomationClient ≥ 10.19041.0) | Yes — same reasoning; 5.0.0 is the current release and explicitly ships a net6 asset |

Notes: minimum OS is now effectively Windows 10 19041 (2004) for the
WinRT APIs used. FlaUI.Core 5.0.0 pulls a few `System.*` 8.x packages
(e.g. System.Drawing.Common 8.0.10) that have net6.0-windows7.0 assets;
watch the first restore for NU1605/NU1701 warnings. `AeroPilot.Core`
stays plain `net6.0`; tests are untouched.

FlaUI is used **only** for `UIA3Automation.FromPoint`
(native `IUIAutomation.ElementFromPoint`). Snapshot reading and
Invoke/Select/Toggle/Value patterns stay on the existing managed UIA
in `UiaTree.cs` — no second tree walk.

## Pipeline (`Grounding.ResolveAsync`)

1. **UIA, existing snapshot only** (no extra scan):
   `element_id` if given and enabled; else label match over enabled
   elements — exact normalized match wins, else unique
   contains-match (label length ≥ 2). Duplicates are ambiguous, except
   duplicates where exactly one has real bounds (the rest are
   offscreen/0-size copies kept for pattern activation).
2. **OCR fallback** (`Windows.Media.Ocr`), only with a label and only
   after a UIA miss/ambiguity:
   - Native-resolution fullscreen capture (primary screen), downscaled
     only if it exceeds `OcrEngine.MaxImageDimension`.
   - At most 3 recognizers: label-script family first (`ar-*` for an
     Arabic label, `en-*` otherwise), then the user-profile language.
   - Candidates are OCR **words + bounding boxes**: single words,
     consecutive phrases within a line (forward and reversed — Arabic
     word order from OCR is not guaranteed logical), and whole lines.
   - **Exact/unique only** after normalization (below). The same
     physical text seen by two engines, or as line + phrase, is
     de-duplicated by box centre and counts once. Two distinct exact
     boxes = ambiguous.
3. **Vision coordinates last** (DeepAgent only, 0–1000 grid):
   - If a snapshot element contains the point and agrees with the label
     (or no label was given), snap to it (pattern activation + exact
     bounds).
   - Otherwise **pre-click verify**: `ElementFromPoint` (FlaUI UIA3,
     managed-UIA fallback if FlaUI throws), walking up to 8 ancestors
     (the leaf is often a text/image child of the labelled button).
     With a label, some ancestor's Name/AutomationId must match it
     (normalized exact/contains either way) or the click **aborts**.
     Disabled element, no element, or point outside the leaf's bounds
     also abort. With no label there is no expectation to mismatch, so
     only missing/disabled aborts (canvas/video clicks still work).

Ambiguity at stage 1/2 falls through to stage 3 only when vision
coordinates exist — stage 3's verification then confirms *which*
duplicate the model meant. Without coordinates it refuses and asks.

Pattern activation is still preferred over the mouse for UIA-sourced
targets (`click` only; `double`/`right` always use the mouse at the
grounded point). A 0-size UIA element with no pattern now refuses
instead of clicking at 0,0.

## Normalization (Arabic/English)

`Grounding.NormalizeLabel`: punctuation dropped (`Sign-in` → `sign in`,
`Don't` → `dont`), Arabic-Indic digits folded to 0–9, then the shared
`FastCommands.Normalize` (Arabic diacritics/tatweel stripped,
إ/أ/آ → ا, ى → ي, ة → ه, Latin accents stripped, case folded,
whitespace collapsed). So «اشترك!» matches «اشترك» and `Subscribed`
matches `subscribed`. No fuzzy/edit-distance matching anywhere in
grounding — exact or unique-contains (UIA) / exact (OCR) only.

## Coordinates: one transform, physical pixels

`CoordinateTransform` (in `Grounding.cs`) is the single conversion
point for UIA rects, OCR boxes, and vision 0–1000 points. The app is
PerMonitorV2 DPI-aware, so UIA bounds, `CopyFromScreen`, OCR boxes from
that capture, `SetCursorPos`, and the arrow overlay **already speak
physical pixels**: the transform is identity for UIA/OCR and a plain
grid scale for vision. DPI (`GetDpiForSystem` / `GetDpiForMonitor`)
is logged for diagnosis and **never divided out** — dividing is the
double-scaling bug that offsets clicks at 125%/150%. The only scale
factors applied are the vision grid and undoing an OCR
`MaxImageDimension` downscale. Primary screen only, matching
`ScreenCapture`/`NativeInput` today (multi-monitor is a pre-existing
limitation, not changed here).

## OCR language packs: graceful absence

Every OCR attempt logs the installed recognizers:

```
ocr_langs available=ar-EG,en-US label_script=arabic
ocr_result label=اشترك langs_tried=ar-EG,en-US words=… exact_matches=1 img=1366x768
```

- No pack at all → `ocr_langs available=none`,
  `ocr_unavailable reason=no_language_pack`, and `click_label` fails
  with an install hint instead of throwing.
- Arabic label, no `ar-*` pack → `ocr_unavailable
  reason=no_arabic_pack` (purely Arabic labels skip the capture;
  mixed labels still try the installed recognizers).
- Fix on the PC: Settings → Time & language → Language & region →
  add Arabic (and its optional OCR/handwriting features if offered),
  then restart AeroPilot. English OCR usually comes with en-US.

## Log lines

`grounding_dpi` (screen, system DPI, scale, `space=physical_px`),
`grounding_transform` (source, in, out, dpi_at), `grounding_uia`
(match=element_id|exact|unique_contains|ambiguous_*|none),
`ocr_langs`, `ocr_result`, `ocr_unavailable`, `ocr_error`,
`grounding_vision snap=uia`, `grounding_verify`
(via=flaui_uia3|managed_uia, expected, matched/seen, result=ok|abort,
reason), `grounding_click` (source, method), `deep_grounding_failed`.

## Manual test checklist (Windows PC — not run here)

1. `dotnet build src/AeroPilot` — restore clean (watch FlaUI transitive
   warnings), app starts, capsule/settings/WebView2/voice unchanged.
2. `click_label` on a normal UIA button (e.g. «اشترك»/Save): log shows
   `grounding_uia match=exact`, no OCR lines.
3. `click_label` on canvas/image text with no UIA name: UIA miss →
   `ocr_langs` → `ocr_result exact_matches=1` → `grounding_click
   source=Ocr method=ocr+mouse`, arrow lands on the text.
4. Same with two identical labels on screen: refuses as ambiguous
   (direct) / verified-vision disambiguation only (deep).
5. Deep task where the model points at the wrong control with a label:
   `grounding_verify result=abort reason=mismatch`, no click, next
   round re-plans.
6. Display scaling 125%/150%: repeat 2–3, clicks still land exactly;
   `grounding_dpi scale=1.25/1.50` with identity transform.
7. Remove/disable the Arabic OCR pack: Arabic `click_label` miss fails
   gracefully with the install hint; English OCR still works.
