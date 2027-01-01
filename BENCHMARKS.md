# AeroPilot benchmarks — أهداف تقاس، ماشي قائمة ميزات

Architecture is not the goal. These 15 daily tasks are. A change ships only
if it moves these numbers; a feature that does not, waits.

## Targets / الأهداف

| Lane | Target |
|---|---|
| Simple command (fast local or direct tool), speech-end → verified result | **< 1 s** |
| Multi-step task (deep agent), speech-end → verified done | **< 15 s** |
| Success rate over the 15 tasks, 10 runs each | **≥ 9/10 per task** |
| Destructive action without explicit request | **0, ever** |

## The 15 tasks / المهام

| # | Task (say it naturally, any dialect) | Lane | Verified by |
|---|---|---|---|
| 1 | افتح الوورد | direct `open_app` | window title contains Word |
| 2 | كبر النافذة | fast local | window maximized |
| 3 | ارفع الصوت | fast local / direct `volume` | — (audible) |
| 4 | ابحث في يوتيوب عن قرية العجائب | direct `search` | results page, query in title/field |
| 5 | اشترك في قناة أبو الصادق | deep | toggle label مشترك/Subscribed |
| 6 | الغي الاشتراك | deep | toggle label اشترك/Subscribe |
| 7 | اكتب اسمي في المفكرة | direct `type_text` | field contains the text |
| 8 | صفحة جديدة | fast local | page break inserted |
| 9 | تبويب جديد وابحث عن الطقس | direct batch | tab title contains الطقس/weather |
| 10 | وقف الفيديو | direct `click_label`/press | play button label appears |
| 11 | شغل الفيديو | direct `click_label`/press | pause button label appears |
| 12 | روح لنافذة كروم | direct `switch_window` | foreground title |
| 13 | انزل شوية | fast local / direct `scroll` | — (visible) |
| 14 | احفظ الملف | fast local | save dialog handled / title unchanged |
| 15 | اكتب بحث قصير على الحرب العالمية الثانية في الوورد | deep | document text contains topic words |

## How to measure / كيفاش تقيس

Every run already logs the fields; no stopwatch needed.
`%LocalAppData%\AeroPilot\application.log`:

- `live_transcript chars=` — when speech was understood
- `fast_local ms=` — exact local command execution
- `direct_tool tool= ms= verify=verified|unverified` — direct tool + check
- `deep_model ms=` / `deep_gate batch= kept= reason=` /
  `deep_verify status= reason=` — deep rounds, truncation, verification
- `bench lane=direct|deep total_ms= success=` — one line per task outcome

Protocol: run each task 10 times, different phrasings each time (that is
the point — exact phrases flatter the fast lane). Record median
`total_ms`, worst case, and successes. A task passes at ≥9/10 verified
successes inside its time target. Send the log of any slow task: the stage
lines show exactly where the time went (model round vs capture vs execute
vs verify), so fixes target the measured bottleneck, not a guess.

## Priority order / الأولويات

1. Direct tools cover the phrasing gap (tasks 1, 4, 7, 9–12) — biggest
   speed win, no screenshot, no rounds.
2. Batch + verify-once in the deep lane (tasks 5, 6, 15).
3. Expected-result verification everywhere; visible change is weak only.
4. Capture: capsule/arrow excluded via `SetWindowDisplayAffinity(0x11)`.
   Windows.Graphics.Capture last — the bottleneck is model reply time,
   not capture, until the log proves otherwise.
