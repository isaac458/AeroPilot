# AeroPilot

مساعد سطح مكتب لنظام Windows مبني بلغة C# / .NET 6 مع واجهة WebView2 زجاجية داكنة، يفصل بين **المسار السريع المحلي** و**الصوت الحي** و**الوكيل البصري في الخلفية**.

A Windows desktop AI assistant rebuilt in C# / .NET 6 with a dark frosted-glass WebView2 UI, splitting **fast local commands**, **Gemini Live voice**, and a **background visual desktop agent**.

![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-blue) ![Version](https://img.shields.io/badge/version-v1.0.0-brightgreen) ![License](https://img.shields.io/badge/license-MIT-green)

## المزايا / Architecture

| نوع الأمر / Command Type | المسار / Lane | الزمن المتوقع / Target |
|---|---|---|
| أوامر نظام مباشرة (افتح المفكرة، كبر النافذة، ارفع الصوت) | كود محلي Win32، بلا نموذج وبلا لقطة | ~1–5 ms |
| أوامر بأي صيغة (ابحث، اكتب، احفظ، افتح مجلد، بدّل نافذة) | أدوات مباشرة بمعاملات من Gemini Live (`open_app`, `search`, `type_text`, `save_file`, `press_keys`, `switch_window`, `click_label`, `scroll`, `volume`, …) | < 1 s |
| محادثة وسؤال على الشاشة | Gemini Live WebSocket، صوت مباشر ثنائي الاتجاه | ~0.5–1.5 s |
| مهام متعددة الخطوات أو بصرية | وكيل عميق في الخلفية (UIA + لقطة JPEG + حواجز أمان وتحقق) | < 15 s هدف |

- **Fast lane** (`src/AeroPilot.Core/FastCommands.cs`): exact whole-utterance commands in Arabic dialects, English, French, and Spanish with zero model latency.
- **Compound & Notepad workflow** (`src/AeroPilot.Core/Compound.cs`, `FastCommands.cs`): splits Arabic pronoun-suffixed verbs (`واحفظها`), strips leading fillers (`فيها`/`جواها`) and quotes when typing, and routes save requests with target location cleanly.
- **Live direct tools** (`src/AeroPilot/GeminiLiveClient.cs`, `DirectExecutor.cs`): keeps running tasks alive while recording/speaking (only explicit Stop cancels), temporarily suppresses AeroPilot global hotkeys during synthetic key chords so `ctrl+shift+s` reaches Notepad instead of triggering Stop.
- **Dark glass UI & 8 offline themes** (`src/AeroPilot/ui/settings.html`, `capsule.html`, `ThemeCatalog.cs`): bundled 2560×1440 local wallpapers with zero runtime downloads, dynamic accent colors synced across logo/controls/capsule, and frameless GPU-transparent floating capsule.
- **Safety & privacy**: API keys are stored in Windows Credential Manager (never in `settings.json`); destructive actions require approval unless Auto Mode is enabled; settings persist in `%LocalAppData%\AeroPilot\settings.json`.

## التثبيت / Download & Install

نزّل آخر إصدار من صفحة [Releases](https://github.com/isaac458/AeroPilot/releases/latest):
- **`AeroPilot-Setup.exe`** — مثبّت Windows (متوافق مع الترقية فوق الإصدارات السابقة من AeroPilot).
- **`AeroPilot-Portable.zip`** — نسخة محمولة مستقلة لا تتطلب تثبيت .NET.
- **`SHA256SUMS.txt`** — بصمات التحقق من سلامة الملفات.

## البناء من المصدر / Build from source

يتطلب `.NET 6 SDK` (`6.0.428+`):

```powershell
dotnet build src\AeroPilot\AeroPilot.csproj -c Release
dotnet run --project tests\AeroPilot.Tests
dotnet run --project src\AeroPilot
```

لبناء حزمة الإصدار المحمولة (والمثبّت إذا كان Inno Setup 6 مثبتاً):

```powershell
.\packaging\build.ps1 -Version 1.0.0
```

## الحدود الصريحة / Honest notes

- التقاط الشاشة يعتمد حالياً على BitBlt (`CopyFromScreen`) وليس Windows.Graphics.Capture بعد.
- إشعارات Windows Toast غير مفعّلة في هذا الإصدار.
- `AeroPilot.Tests` يحتوي حالياً على 22 اختباراً قديماً فاشلاً (20 من نسخ سابقة + 2 من قيم الثيم الافتراضية القديمة قبل إعادة التصميم)، بينما تنجح اختبارات `compound` و`v118`.
- خلفية `sunset-shore` مُعدّلة لونيّاً من أصل محلي محزّم؛ انظر [CREDITS.md](CREDITS.md).
- تم استبدال النسخة السابقة المبنية بـ Python بالكامل بهذه النسخة المبنية بـ C# / .NET 6.

## التوثيق الإضافي

- [BENCHMARKS.md](BENCHMARKS.md) — أهداف القياس والمهام المرجعية.
- [GROUNDING.md](GROUNDING.md) — تفاصيل ربط العناصر بـ UIA وOCR.
- [CREDITS.md](CREDITS.md) — مصادر الأصول والخلفيات.
