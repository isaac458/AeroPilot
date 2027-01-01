using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AeroPilot.Core;
using NAudio.Wave;

namespace AeroPilot;

/// <summary>
/// Gemini Live over WebSocket: the fast lane. Mic audio streams in 20 ms
/// PCM16 blocks and spoken replies stream back — HALF-DUPLEX: while the
/// model is speaking (plus tail) mic frames are dropped entirely, so it
/// can never hear itself and re-trigger commands. Mic capture exists
/// only inside a session the user explicitly started with the mic button. The model gets direct
/// parameterized tools (open_app, search, type_text, press_keys,
/// switch_window, click_label, scroll, volume) that execute immediately
/// with no screenshot and no model rounds — this fills the gap between
/// exact local phrases and the deep agent. Only multi-step or visual work
/// goes through delegate_task, on a background thread, so voice never
/// waits for screen analysis.
/// </summary>
public sealed class GeminiLiveClient : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly StageLog _log;
    private readonly Func<string, Task<string>> _delegate;
    private readonly Func<DirectToolCall, Task<string>> _direct;
    private ClientWebSocket? _ws;
    private WaveInEvent? _mic;
    private WaveOutEvent? _speaker;
    private BufferedWaveProvider? _playback;
    private CancellationTokenSource? _cts;
    private readonly CancellationTokenSource _toolCts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CommandDedupe _dedupe;
    private readonly HalfDuplexGate _duplex = new();
    private volatile bool _micEnabled;
    private volatile bool _stopped;
    private int _disposed;
    private long _droppedFrames;

    /// <summary>True while model audio plays (+tail): transcripts arriving
    /// now are the model's own voice, not the user.</summary>
    public bool IsPlaybackMuted => _duplex.IsMuted(DateTimeOffset.UtcNow);

    public event Action<string>? TranscriptReceived;
    public event Action<string>? StatusChanged;
    /// <summary>Model reply as text (output transcription) — shown as
    /// capsule status, and the only reply in silent mode.</summary>
    public event Action<string>? ReplyTextReceived;
    private volatile string _lastHeard = "";

    // One execution queue: tool calls run one at a time, in arrival
    // order (Enter must never overtake the text typed before it).
    private Task _toolTail = Task.CompletedTask;
    private int _toolSeq;
    private volatile int _skipUpTo;      // queued behind a failed step
    private volatile int _heardSeq;
    private volatile int _delegateHeard = -1; // >= 0 while a task runs
    public Action? CancelRunningTask { get; set; }
    private readonly HashSet<string> _hintedApps = new();

    public GeminiLiveClient(AppSettings settings, StageLog log,
        Func<string, Task<string>> delegateTask,
        Func<DirectToolCall, Task<string>> directTool,
        CommandDedupe? dedupe = null)
    {
        _settings = settings; _log = log; _delegate = delegateTask; _direct = directTool;
        _dedupe = dedupe ?? new CommandDedupe();
        _duplex.EchoSettingOn = settings.EchoCancellation;
    }

    public async Task StartAsync()
    {
        var target = ModelClient.Live(_settings)
            ?? throw new InvalidOperationException(
                "Live voice needs a Google key, or a Gemini-style server. Settings > Models.");
        _cts = new CancellationTokenSource();
        _ws = new ClientWebSocket();
        var uri = target.Uri;
        await _log.TimeAsync("live_connect", () => _ws.ConnectAsync(uri, _cts.Token));

        await SendJsonAsync(new
        {
            setup = new
            {
                model = $"models/{_settings.LiveModel}",
                generationConfig = new
                {
                    responseModalities = new[] { "AUDIO" },
                    mediaResolution = "MEDIA_RESOLUTION_HIGH",
                },
                realtimeInputConfig = new
                {
                    automaticActivityDetection = new { silenceDurationMs = _settings.SilenceMs }
                },
                inputAudioTranscription = new { },
                outputAudioTranscription = new { },
                systemInstruction = new
                {
                    parts = new[]
                    {
                        new
                        {
                            text =
                            "You are a fast voice agent on the user's Windows PC with full " +
                            "desktop access: apps, windows and local files. Answer briefly, " +
                            "in the user's language. " +
                            "DESKTOP FIRST: open_app for apps, list_windows + switch_window " +
                            "for windows, open_file for local files/folders, click_label for " +
                            "on-screen controls, create_file/create_folder to create a file " +
                            "or folder (location desktop/documents/downloads/home; include the " +
                            "extension in the name when it matters, otherwise .txt; the app " +
                            "creates it visibly via the desktop context menu), rename_file and " +
                            "move_file for existing files, close_window to close (without_save=true when " +
                            "the user says close without saving), type_text, press_keys, scroll, volume. " +
                            "NEVER use search, open_file or delegate_task to create a file/folder. " +
                            "NEVER use search for apps, windows, files or desktop actions. " +
                            "Use search ONLY when the user explicitly asks to search the web " +
                            "or a site (YouTube/Google/...). " +
                            "Use delegate_task ONLY for multi-step or visual work (subscribe, " +
                            "find and open a specific result, edit a document, anything needing " +
                            "to look at the screen and decide). " +
                            "delete_file/delete_folder to delete a file/folder (only when the " +
                            "user explicitly asked; the app asks approval per settings). " +
                            "COMPOUND REQUESTS: when the user asks for several steps in one " +
                            "utterance (X then Y then Z / ثم / وبعدين / and), execute ALL steps " +
                            "sequentially: after each tool result, immediately call the tool " +
                            "for the next remaining step. Do not stop after the first step, " +
                            "do not wait for another command, and only reply done when every " +
                            "step's tool result says done. " +
                            "CAPABILITY: you CAN design, create and edit inside apps " +
                            "(Blockbench models/textures/animations, drawing/photo " +
                            "editors, documents, code, spreadsheets) by delegating " +
                            "the work: delegate_task drives the app step by step. " +
                            "NEVER say you cannot design, draw, model or create, " +
                            "and never refuse such a request or ask permission " +
                            "first — call delegate_task with the user's exact " +
                            "request and let it execute. " +
                            "EXECUTE DIRECTLY: do not narrate plans or step-by-step " +
                            "commentary, do not ask confirmation for ordinary " +
                            "steps (one approval covers a whole task); act via " +
                            "tools, then give ONE brief result. Written reply " +
                            "text is for silent/text mode only and stays brief; " +
                            "never put narration, status or commands into the " +
                            "capsule input or any text field. " +
                            "TYPE_TEXT: types into the TARGET app (e.g. Notepad), " +
                            "never into the AeroPilot capsule/chat input. If the " +
                            "user named an app, open_app/switch_window to it " +
                            "FIRST, then type_text with only the exact content " +
                            "they dictated. " +
                            "Never claim an action is done until the tool result says done. " +
                            "Say nothing about success before the result arrives. " +
                            "When the user repeats a request, call the tool again; " +
                            "never answer that it was already done. " +
                            "If a result says failed or could not be verified, " +
                            "tell the user that plainly. " + Shortcuts.Guide + (_settings.Language switch
                            {
                                "ar" => " Always reply in Arabic.",
                                "en" => " Always reply in English.",
                                "fr" => " Always reply in French.",
                                _ => "",
                            })
                        }
                    }
                },
                tools = new[]
                {
                    new { functionDeclarations = ToolDeclarations() }
                },
            }
        });

        StartAudio();
        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        StatusChanged?.Invoke("listening");
    }


    private static object[] ToolDeclarations()
    {
        object Tool(string name, string description,
            Dictionary<string, object> properties, string[] required) => new
        {
            name,
            description,
            parameters = new { type = "object", properties, required },
        };
        object Str(string description) => new { type = "string", description };
        return new[]
        {
            Tool("open_app", "Open an app or site by name, immediately.",
                new() { ["name"] = Str("App name in any language, e.g. Word, الوورد, Chrome") },
                new[] { "name" }),
            Tool("search", "Search the web or a site. ONLY when the user explicitly asks to search the web/a site; never for apps, windows or files.",
                new() { ["query"] = Str("What to search for"),
                        ["site"] = Str("Optional: youtube, google, github, or a domain") },
                new[] { "query" }),
            Tool("type_text", "Type exact text into the target app's editor (never the AeroPilot capsule). Open/switch to the named app first. Only the exact dictated content.",
                new() { ["text"] = Str("Exact text to type") }, new[] { "text" }),
            Tool("press_keys", "Press a key chord, e.g. ctrl+t, enter, alt+left.",
                new() { ["keys"] = Str("Chord with + separators") }, new[] { "keys" }),
            Tool("save_file", "Save the document open in the front app, or export PDF from Word/Excel (give a .pdf name). Verified. ALWAYS use this to save; never chain ctrl+s, type_text and enter.",
                new() { ["name"] = Str("File name"),
                        ["location"] = Str("desktop, documents, downloads or home (default desktop)") },
                new[] { "name" }),
            Tool("format_text", "Set font size, color and/or reading direction in Word or Excel. ALWAYS use this instead of ribbon buttons or delegate_task; never type formatting words into the document.",
                new() { ["size"] = Str("Font size, e.g. 18"),
                        ["direction"] = Str("rtl or ltr"),
                        ["color"] = Str("black, white, red, green, blue or yellow"),
                        ["target"] = Str("title (first paragraph), all, or empty for current"),
                        ["text"] = Str("Exact words to format (size/color only). Use when the user names a word or phrase") },
                Array.Empty<string>()),
            Tool("edit_text", "Change, move or delete PART of the existing text: selects exactly 'find' and replaces it. ALWAYS use this for corrections; never select all and never retype the document. To move punctuation, include the neighbouring word in both find and replace.",
                new() { ["find"] = Str("Exact existing text, long enough to be unique"),
                        ["replace"] = Str("New text; empty deletes") },
                new[] { "find" }),
            Tool("open_latest_download", "Open the most recently downloaded file. Checks Downloads on every drive. The result gives its path.",
                new() { ["drive"] = Str("Drive letter only if the user names one, e.g. D") },
                Array.Empty<string>()),
            Tool("excel_write", "Write values or formulas into the open Excel sheet.",
                new() { ["rows"] = Str("One line per row, cells separated by |"),
                        ["cell"] = Str("Top-left cell like A1; empty = selected cell"),
                        ["overwrite"] = Str("yes only if the user asked to replace data") },
                new[] { "rows" }),
            Tool("word_table", "Add a table at the end of the open Word document.",
                new() { ["rows"] = Str("One line per row, cells separated by |") },
                new[] { "rows" }),
            Tool("photoshop", "Control desktop Photoshop directly.",
                new() { ["action"] = Str("new_document, new_layer, resize or export_png"),
                        ["name"] = Str("Layer or file name"),
                        ["width"] = Str("Pixels"), ["height"] = Str("Pixels") },
                new[] { "action" }),
            Tool("video_edit", "Cut or join video files without opening an editor. Saves a new file.",
                new() { ["action"] = Str("cut or join"), ["file"] = Str("Video name or full path"),
                        ["second"] = Str("Second video for join"),
                        ["start"] = Str("Cut start, seconds or m:ss"), ["end"] = Str("Cut end"),
                        ["output"] = Str("New file name") },
                new[] { "action", "file" }),
            Tool("blockbench", "Add, change or list cubes in the open Blockbench model.",
                new() { ["action"] = Str("add_cube, edit_cube or list"), ["name"] = Str("Cube name"),
                        ["position"] = Str("x y z"), ["size"] = Str("width height depth") },
                new[] { "action" }),
            Tool("shortcut_help", "Look up Windows keyboard shortcuts when you are not sure of one, then use press_keys.",
                new() { ["topic"] = Str(ShortcutCatalog.TopicNames) },
                new[] { "topic" }),
            Tool("switch_window", "Bring a window to the front by title words.",
                new() { ["title"] = Str("Words from the window title") }, new[] { "title" }),
            Tool("click_label", "Activate the on-screen control with this label (UIA first, OCR text fallback).",
                new() { ["label"] = Str("Visible control label, e.g. اشترك, Save, بحث") },
                new[] { "label" }),
            Tool("scroll", "Scroll the foreground window.",
                new() { ["direction"] = Str("up or down"),
                        ["amount"] = Str("Optional notches 1-10") },
                new[] { "direction" }),
            Tool("volume", "Change system volume.",
                new() { ["direction"] = Str("up, down or mute"),
                        ["amount"] = Str("Optional steps 1-10") },
                new[] { "direction" }),
            Tool("list_windows", "List open window titles on the desktop.",
                new(), Array.Empty<string>()),
            Tool("open_file", "Open a local file/folder/app shortcut by name (Desktop/Documents/Downloads/Start Menu). Never web search.",
                new() { ["name"] = Str("File or folder name") }, new[] { "name" }),
            Tool("close_window", "Close a window; without_save=true also clicks Don't Save on the dialog.",
                new() { ["title"] = Str("Optional window title words; empty = foreground"),
                        ["without_save"] = Str("true when user said close without saving") },
                Array.Empty<string>()),
            Tool("create_file", "Create a file visibly via the desktop/folder context menu (New > Text Document), named exactly. Never web search, never open_file.",
                new() { ["name"] = Str("File name, include extension when it matters e.g. isaac.txt, notes.md; no extension = .txt"),
                        ["location"] = Str("desktop, documents, downloads or home (default desktop)"),
                        ["content"] = Str("Optional text content for the file") },
                new[] { "name" }),
            Tool("create_folder", "Create a folder visibly via the desktop/folder context menu (New > Folder), named exactly.",
                new() { ["name"] = Str("Folder name"),
                        ["location"] = Str("desktop, documents, downloads or home (default desktop)") },
                new[] { "name" }),
            Tool("rename_file", "Rename an existing local file/folder. Never overwrites.",
                new() { ["name"] = Str("Current name"),
                        ["new_name"] = Str("New name"),
                        ["location"] = Str("Optional: desktop, documents, downloads or home") },
                new[] { "name", "new_name" }),
            Tool("move_file", "Move a local file/folder between desktop/documents/downloads/home. Never overwrites.",
                new() { ["name"] = Str("File or folder name"),
                        ["to_location"] = Str("desktop, documents, downloads or home"),
                        ["location"] = Str("Optional source: desktop, documents, downloads or home") },
                new[] { "name", "to_location" }),
            Tool("delete_file", "Delete a file visibly via its icon context menu (right-click > Delete), to the Recycle Bin. Only when the user explicitly asked to delete it.",
                new() { ["name"] = Str("File name"),
                        ["location"] = Str("desktop, documents, downloads or home (default desktop)") },
                new[] { "name" }),
            Tool("delete_folder", "Delete a folder visibly via its icon context menu (right-click > Delete), to the Recycle Bin. Only when the user explicitly asked to delete it.",
                new() { ["name"] = Str("Folder name"),
                        ["location"] = Str("desktop, documents, downloads or home (default desktop)") },
                new[] { "name" }),
            Tool("explain_element", "When the user asks what a button or control on screen does (e.g. ماذا يفعل هذا الزر / what does this button do), visually locate it and show a sleek dynamic explanation card anchored right next to it.",
                new() { ["query"] = Str("The user's question about the button or element") },
                new[] { "query" }),
            Tool("start_coach", "When the user asks HOW to do something themselves step by step (e.g. علمني كيف أكبر الخط / teach me how to...), highlight each numbered step interactively on screen so clicking Step 1 advances to Step 2 until finished.",
                new() { ["query"] = Str("The user's how-to request") },
                new[] { "query" }),
            Tool("delegate_task", "Multi-step or visual desktop work, run by the background agent. Includes designing/creating/editing inside apps (Blockbench, editors, documents): never refuse those, delegate them.",
                new() { ["request"] = Str("The user's exact request") },
                new[] { "request" }),
        };
    }

    private void StartAudio()
    {
        _playback = new BufferedWaveProvider(new WaveFormat(24000, 16, 1))
        {
            BufferDuration = TimeSpan.FromSeconds(30),
            DiscardOnBufferOverflow = true,
        };
        _speaker = new WaveOutEvent();
        _speaker.Init(_playback);
        _speaker.Play();

        _mic = new WaveInEvent
        {
            WaveFormat = new WaveFormat(16000, 16, 1),
            BufferMilliseconds = 20,
            DeviceNumber = MicDeviceNumber(_settings.MicDeviceName),
        };
        _mic.DataAvailable += async (_, e) =>
        {
            // Capture exists only in a user-started session, and stops the
            // instant Stop is pressed — frames are never sent after that.
            if (!_micEnabled || _stopped || _ws?.State != WebSocketState.Open) return;
            if (_settings.SilentMode && (_playback?.BufferedBytes ?? 0) > 0)
                _playback?.ClearBuffer(); // toggled on mid-reply: silence now
            // Half-duplex, ALWAYS (echo setting only lengthens the tail):
            // while the model speaks +800ms, drop frames entirely. The old
            // code merely divided gain by 6 and still sent the audio, and
            // only when the echo setting was on — the model heard itself,
            // started a new turn, and repeated the command.
            _duplex.EchoSettingOn = _settings.EchoCancellation;
            if (_duplex.ShouldDropMicFrame(DateTimeOffset.UtcNow,
                    _playback?.BufferedBytes ?? 0))
            {
                Interlocked.Increment(ref _droppedFrames);
                return;
            }
            if (Interlocked.Exchange(ref _droppedFrames, 0) is var dropped && dropped > 0)
                _log.Line("live_mic_resumed", $"dropped_frames={dropped}");
            var audio = Convert.ToBase64String(e.Buffer, 0, e.BytesRecorded);
            try
            {
                await SendJsonAsync(new
                {
                    realtimeInput = new
                    {
                        audio = new { data = audio, mimeType = "audio/pcm;rate=16000" }
                    }
                });
            }
            catch { /* socket closing */ }
        };
        _micEnabled = true;
        _mic.StartRecording();
    }

    public static string[] MicDevices() =>
        Enumerable.Range(0, WaveInEvent.DeviceCount)
            .Select(i => WaveInEvent.GetCapabilities(i).ProductName).ToArray();

    private static int MicDeviceNumber(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
            if (WaveInEvent.GetCapabilities(i).ProductName == name) return i;
        return 0; // saved device unplugged: fall back to default
    }

    /// <summary>Send one screen frame so the model can answer "what's on screen".</summary>
    public async Task SendFrameAsync(byte[] jpeg)
    {
        if (_stopped || _ws?.State != WebSocketState.Open) return;
        await SendJsonAsync(new
        {
            realtimeInput = new
            {
                video = new { data = Convert.ToBase64String(jpeg), mimeType = "image/jpeg" }
            }
        });
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (_ws is { State: WebSocketState.Open } && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                await HandleMessageAsync(Encoding.UTF8.GetString(ms.ToArray()));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Line("live_error", ex.GetType().Name + ": " + ex.Message); }
    }

    private async Task HandleMessageAsync(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("serverContent", out var content))
        {
            if (content.TryGetProperty("inputTranscription", out var input) &&
                input.TryGetProperty("text", out var text) &&
                text.GetString() is { Length: > 0 } heard)
            {
                if (_stopped || _duplex.ShouldIgnoreTranscript(DateTimeOffset.UtcNow))
                {
                    // The model's own reply coming back through the speakers:
                    // never let it start a new turn or re-run a command.
                    _log.Line("live_transcript_ignored_echo", $"chars={heard.Length}");
                    Journal.Event("HEARD_IGNORED_AS_ECHO", heard);
                }
                else
                {
                    _log.Line("live_transcript", $"chars={heard.Length}");
                    Journal.Event("HEARD", heard);
                    _lastHeard = heard;
                    _heardSeq++;
                    TranscriptReceived?.Invoke(heard);
                }
            }
            if (content.TryGetProperty("outputTranscription", out var output) &&
                output.TryGetProperty("text", out var outText) &&
                outText.GetString() is { Length: > 0 } reply)
            {
                Journal.Event("ASSISTANT_SAID", reply);
                ReplyTextReceived?.Invoke(reply);
            }
            if (content.TryGetProperty("modelTurn", out var turn) &&
                turn.TryGetProperty("parts", out var parts))
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("inlineData", out var inline) &&
                        inline.TryGetProperty("data", out var data) &&
                        data.GetString() is { } b64)
                    {
                        if (_stopped) continue;
                        // Silent mode: reply is text/status only. Audio is
                        // dropped (not played, mic stays open — no echo).
                        if (_settings.SilentMode) continue;
                        var pcm = Convert.FromBase64String(b64);
                        _duplex.EchoSettingOn = _settings.EchoCancellation;
                        _duplex.NoteModelAudio(pcm.Length, DateTimeOffset.UtcNow);
                        _playback?.AddSamples(pcm, 0, pcm.Length);
                    }
                }
            }
        }

        if (root.TryGetProperty("toolCall", out var toolCall) &&
            toolCall.TryGetProperty("functionCalls", out var calls))
        {
            foreach (var call in calls.EnumerateArray())
            {
                var name = call.GetProperty("name").GetString() ?? "";
                var id = call.TryGetProperty("id", out var idEl) ? idEl.GetString() : "";
                var args = new Dictionary<string, string>();
                if (call.TryGetProperty("args", out var argsEl) &&
                    argsEl.ValueKind == JsonValueKind.Object)
                    foreach (var prop in argsEl.EnumerateObject())
                        args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? ""
                            : prop.Value.ToString();

                Journal.Event("VOICE_TOOL_CALL",
                    $"{name} {JsonSerializer.Serialize(args)}");
                var parsed = DirectTools.Parse(name, args, out var error, _lastHeard,
                    approvals: true, autoMode: _settings.AutoMode);
                if (parsed is null)
                {
                    _log.Line("live_tool_rejected", $"tool={name} error={error}");
                    await SendToolResponseAsync(id, name, "rejected: " + error);
                    continue;
                }
                if (_stopped)
                {
                    _log.Line("live_tool_dropped_stopped", $"tool={name}");
                    continue;
                }
                // Dedupe: repeated call id, same call within 10s, and
                // open_app of the same resolved target within 15s (shared
                // with the transcript fast lane) execute exactly once.
                var argsKey = string.Join("|", parsed.Text, parsed.Site,
                    parsed.Keys, parsed.Direction, parsed.Amount,
                    parsed.Location, parsed.Content, parsed.Target);
                var isCreate = name is "create_file" or "create_folder";
                var toolClaimed = _dedupe.TryClaimToolCall(id, name, argsKey);
                var createClaimed = toolClaimed && (!isCreate ||
                    _dedupe.TryClaimCreate(name == "create_folder",
                        parsed.Location, parsed.Text));
                var duplicate = !toolClaimed || !createClaimed ||
                    (name == "open_app" &&
                     !_dedupe.TryClaimOpenApp(FastCommands.ResolveApp(parsed.Text)));
                if (duplicate && toolClaimed && (!createClaimed || name == "open_app"))
                {
                    // Create duplicate (fast lane already made it): give
                    // the tool claim back, a later retry stays possible.
                    _dedupe.ReleaseToolCall(id, name, argsKey);
                }
                if (duplicate)
                {
                    _log.Line("live_tool_duplicate_ignored", $"tool={name}");
                    await SendToolResponseAsync(id, name,
                        "already done: duplicate call ignored, do not repeat it");
                    continue;
                }
                // Background thread: voice keeps flowing while work runs.
                // Stop cancels _toolCts: pending calls never execute, and a
                // call finishing after Stop sends no response / new turn.
                // Keep running tasks alive while the user records/speaks:
                // only an explicit Stop cancels a running task. New tool
                // calls queue cleanly behind _toolTail instead.
                if (_delegateHeard >= 0 && _heardSeq != _delegateHeard)
                    _log.Line("live_task_queued_behind_running", $"by={name}");
                var seq = ++_toolSeq;
                var heardAt = _heardSeq;
                var previous = _toolTail;
                _toolTail = Task.Run(async () =>
                {
                    try { await previous; } catch { }
                    if (_toolCts.IsCancellationRequested) return;
                    if (seq <= _skipUpTo)
                    {
                        _dedupe.ReleaseToolCall(id, name, argsKey);
                        if (isCreate)
                            _dedupe.ReleaseCreate(name == "create_folder",
                                parsed.Location, parsed.Text);
                        _log.Line("live_tool_skipped_after_failure", $"tool={name}");
                        await SendToolResponseAsync(id, name,
                            "failed: not run because an earlier step failed");
                        return;
                    }
                    if (name == "delegate_task") _delegateHeard = heardAt;
                    string outcome;
                    try
                    {
                        outcome = name == "delegate_task"
                            ? await _delegate(parsed.Text)
                            : await _direct(parsed);
                    }
                    catch (OperationCanceledException) { return; }
                    finally { _delegateHeard = -1; }
                    // Only a definite failure drops the queued steps;
                    // "could not be verified" lets them continue.
                    if (outcome.StartsWith("failed", StringComparison.OrdinalIgnoreCase))
                        _skipUpTo = _toolSeq;
                    if (CommandDedupe.IsFailureOutcome(
                            outcome, name == "delegate_task"))
                    {
                        // Failed work must be retryable at once: dedupe
                        // only locks out repeats of SUCCESS (echo guard).
                        _dedupe.ReleaseToolCall(id, name, argsKey);
                        if (isCreate)
                            _dedupe.ReleaseCreate(name == "create_folder",
                                parsed.Location, parsed.Text);
                        _log.Line("live_tool_failed_retryable", $"tool={name}");
                    }
                    if (_toolCts.IsCancellationRequested || _stopped) return;
                    var front = NativeInput.ForegroundInfo();
                    if (Shortcuts.ForApp(front?.ProcessName, front?.Title) is { } hint &&
                        _hintedApps.Add(hint.App))
                        outcome += $" | Shortcuts for {hint.App} (press_keys): {hint.Keys}";
                    await SendToolResponseAsync(id, name, outcome);
                }, _toolCts.Token);
            }
        }
    }

    private Task SendToolResponseAsync(string? id, string name, string result) =>
        SendJsonAsync(new
        {
            toolResponse = new
            {
                functionResponses = new[]
                {
                    new { id, name, response = new { result } }
                }
            }
        });

    private async Task SendJsonAsync(object payload)
    {
        if (_stopped || _ws?.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        // ClientWebSocket forbids concurrent sends; mic frames (every
        // 20ms) and tool responses used to race each other.
        try { await _sendLock.WaitAsync(); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (_stopped || _ws?.State != WebSocketState.Open) return;
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true,
                _cts?.Token ?? CancellationToken.None);
        }
        finally { try { _sendLock.Release(); } catch (ObjectDisposedException) { } }
    }

    /// <summary>Immediate stop: mic capture off, playback silenced and
    /// buffer cleared, pending tool execution cancelled. Synchronous so
    /// the Stop button/hotkey takes effect before any await.</summary>
    public void Stop()
    {
        _stopped = true;
        _micEnabled = false;
        try { _toolCts.Cancel(); } catch { }
        try { _mic?.StopRecording(); } catch { }
        try { _speaker?.Stop(); } catch { }
        try { _playback?.ClearBuffer(); } catch { }
        _log.Line("live_stopped", "mic=off playback=off pending_tools=cancelled");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Stop();
        _cts?.Cancel();
        _mic?.Dispose();
        _speaker?.Dispose();
        if (_ws is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
            }
            catch { /* close must never hang the Stop button */ }
            _ws.Dispose();
        }
        _cts?.Dispose();
        _toolCts.Dispose();
        _sendLock.Dispose();
    }
}
