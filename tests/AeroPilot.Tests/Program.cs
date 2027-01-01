using AeroPilot.Core;

var failures = 0;
void Check(bool cond, string name)
{
    Console.WriteLine((cond ? "PASS " : "FAIL ") + name);
    if (!cond) failures++;
}

// Fast commands: exact, multilingual, no guessing.
Check(FastCommands.TryParse("افتح الوورد")?.Argument == "Microsoft Word", "open word ar");
Check(FastCommands.TryParse("افتح لي الكروم")?.Argument == "chrome", "open chrome dialect");
Check(FastCommands.TryParse("open notepad")?.Argument == "notepad", "open notepad en");
Check(FastCommands.TryParse("كبر النافذة")?.Action == FastAction.MaximizeWindow, "maximize ar");
Check(FastCommands.TryParse("صفحة جديدة")?.Action == FastAction.NewPage, "new page ar");
Check(FastCommands.TryParse("تبويب جديد")?.Action == FastAction.NewTab, "new tab ar");
Check(FastCommands.TryParse("ارفع الصوت")?.Action == FastAction.VolumeUp, "volume ar");
Check(FastCommands.TryParse("افتح قناة أبو الصادق") is null, "unknown open is not fast");
Check(FastCommands.TryParse("اشترك في القناة") is null, "subscribe is not fast");
Check(FastCommands.TryParse("") is null, "empty");

// Router: fast / conversation / deep split.
Check(Router.Decide("افتح الوورد").Kind == RouteKind.FastLocal, "route fast");
Check(Router.Decide("وش مكتوب قدامي؟").Kind == RouteKind.LiveConversation, "route question");
Check(Router.Decide("اشترك في قناة أبو الصادق").Kind == RouteKind.DeepAgent, "route subscribe deep");
Check(Router.Decide("ابحث عن قرية العجائب واشترك فيها").Kind == RouteKind.DeepAgent, "route compound deep");
Check(Router.Decide("").Kind == RouteKind.AskUser, "route empty");

// Gates: destructive guard, caps, repeats, coords.
var g = new ActionGates();
Check(!g.Check(new DesktopAction("press", Keys: "BackSpace"), "اكتب اسحاق", true).Allowed,
    "unasked backspace blocked");
Check(g.Ended, "destructive guard ends turn");

g = new ActionGates();
Check(g.Check(new DesktopAction("press", Keys: "BackSpace"), "احذف الحرف", true).Allowed, "asked delete 1");
Check(g.Check(new DesktopAction("press", Keys: "BackSpace"), "احذف الحرف", true).Allowed, "asked delete 2");
Check(!g.Check(new DesktopAction("press", Keys: "BackSpace"), "احذف الحرف", true).Allowed, "backspace cap");

g = new ActionGates();
Check(!g.Check(new DesktopAction("click", X: 958, Y: 1200), "اضغط", true).Allowed, "coords out of frame");
Check(!g.Ended, "coord feedback not fatal");
Check(g.Check(new DesktopAction("click", X: 958, Y: 981), "اضغط", true).Allowed, "valid coords after fix");

g = new ActionGates();
Check(g.Check(new DesktopAction("click", X: 500, Y: 500), "اضغط", true).Allowed, "click once");
g.ObserveResult(new DesktopAction("click", X: 500, Y: 500), visibleChange: false);
Check(!g.Check(new DesktopAction("click", X: 510, Y: 505), "اضغط", true).Allowed, "no-change repeat blocked");

g = new ActionGates(maxRounds: 2);
g.Check(new DesktopAction("wait"), "x", true);
g.Check(new DesktopAction("click", X: 100, Y: 100), "x", true);
Check(!g.Check(new DesktopAction("click", X: 200, Y: 200), "x", true).Allowed, "round limit");

g = new ActionGates();
Check(!g.Check(new DesktopAction("click", X: 500, Y: 500, Effect: "send"), "ارسل", approved: false).Allowed,
    "send needs approval");
Check(g.Check(new DesktopAction("click", X: 500, Y: 500, Effect: "send"), "ارسل", approved: true).Allowed,
    "send approved");

Check(ActionGates.HasDeleteIntent("امسح هذا"), "delete intent ar");
Check(!ActionGates.HasDeleteIntent("اكتب هذا"), "no delete intent");


// Direct tools: parameterized, validated, destructive keys refused.
var call = DirectTools.Parse("open_app", new Dictionary<string,string>{{"name","الوورد"}}, out _);
Check(call?.Text == "الوورد", "direct open_app");
Check(FastCommands.ResolveApp("الوورد") == "Microsoft Word", "resolve app ar");
Check(DirectTools.Parse("press_keys", new Dictionary<string,string>{{"keys","BackSpace"}}, out var err) is null
    && err.Contains("destructive"), "direct backspace refused");
Check(DirectTools.Parse("scroll", new Dictionary<string,string>{{"direction","sideways"}}, out _) is null,
    "direct scroll direction validated");
Check(DirectTools.Parse("volume", new Dictionary<string,string>{{"direction","up"},{"amount","99"}}, out _)?.Amount == 10,
    "direct volume amount clamped");
Check(DirectTools.SearchUrl("قرية العجائب", "youtube").StartsWith("https://www.youtube.com/results"),
    "search url youtube");
Check(DirectTools.SearchUrl("x", "example.com").Contains("site%3Aexample.com"), "search url site");
Check(DirectTools.Parse("nope", new Dictionary<string,string>(), out _) is null, "unknown tool refused");

// Batches: validated whole, truncated after mutation click.
g = new ActionGates();
var batch = g.CheckBatch(new[]
{
    new DesktopAction("click", Label: "بحث"),
    new DesktopAction("type", Text: "قرية العجائب"),
    new DesktopAction("press", Keys: "enter"),
}, "ابحث", true);
Check(batch.Allowed && batch.Actions.Count == 3 && !batch.Truncated, "batch click+type+enter kept");

g = new ActionGates();
batch = g.CheckBatch(new[]
{
    new DesktopAction("type", Text: "x"),
    new DesktopAction("click", X: 500, Y: 500),
    new DesktopAction("click", X: 600, Y: 600),
}, "اكتب واضغط", true);
Check(batch.Allowed && batch.Truncated && batch.Actions.Count == 2,
    "batch truncated at first click after mutation");

g = new ActionGates();
batch = g.CheckBatch(new[]
{
    new DesktopAction("click", X: 500, Y: 500),
    new DesktopAction("press", Keys: "BackSpace"),
}, "اكتب", true);
Check(!batch.Allowed && batch.Actions.Count == 0, "batch with unasked delete rejected whole");

g = new ActionGates();
batch = g.CheckBatch(new[]
{
    new DesktopAction("click", X: 500, Y: 1200),
    new DesktopAction("type", Text: "x"),
}, "اضغط", true);
Check(!batch.Allowed && batch.Actions.Count == 0, "batch bad coords rejected whole");

// Verification: expected state, visible change is weak only.
var state = new StateSnapshot("Document1 - Word",
    new[] { "اسحاق" }, new[] { "مشترك", "بحث" }, VisibleChange: true);
Check(Verification.Evaluate(new Expectation("window_title", "word"), state).IsVerified,
    "verify window title");
Check(Verification.Evaluate(new Expectation("field_contains", "اسحاق"), state).IsVerified,
    "verify field contains");
Check(Verification.Evaluate(new Expectation("toggle_label", "مشترك"), state).IsVerified,
    "verify toggle label");
Check(Verification.Evaluate(new Expectation("toggle_label", "اشترك"), state).Status == VerifyStatus.Weak,
    "visible change does not verify toggle");
Check(Verification.Evaluate(Expectation.None, state).Status == VerifyStatus.Weak,
    "visible change alone is weak");
Check(Verification.Evaluate(Expectation.None, new StateSnapshot()).Status == VerifyStatus.Unverified,
    "no change no expectation unverified");

// Formerly-soon settings: fuzzy, fast-lane toggle, approval, schedule.
Check(FastCommands.TryParse("كبر النافذةة", fuzzy: true)?.Action == FastAction.MaximizeWindow, "fuzzy phrase");
Check(FastCommands.TryParse("كبر النافذةة") is null, "fuzzy off is exact");
Check(FastCommands.TryParse("افتح الووردد", fuzzy: true)?.Argument == "Microsoft Word", "fuzzy app");
Check(Router.Decide("افتح الوورد", new AppSettings { FastLaneEnabled = false }).Kind != RouteKind.FastLocal, "fast lane off");
Check(Policies.NeedsTerminalPaymentApproval(new[] { new DesktopAction("type", Text: "powershell") }), "terminal approval hint");
Check(Policies.ApprovalRequired(new AppSettings(), new[] { new DesktopAction("click", Label: "ادفع") }), "payment approval");
Check(!Policies.ApprovalRequired(new AppSettings { AutoMode = true }, new[] { new DesktopAction("click", Effect: "send") }), "auto mode skips approval");
var sched = new AppSettings { DailyTaskEnabled = true, DailyTaskText = "افتح الوورد", DailyTaskTime = "09:00" };
Check(Policies.DailyDue(sched, new DateTime(2026, 12, 31, 9, 0, 30), justOpened: false), "daily due");
sched.LastDailyTaskRun = "2026-12-31";
Check(!Policies.DailyDue(sched, new DateTime(2026, 12, 31, 9, 0, 30), justOpened: false), "daily once");
sched.LastDailyTaskRun = "";
Check(!Policies.DailyDue(sched, new DateTime(2026, 12, 31, 12, 0, 0), justOpened: true), "missed off");
sched.RunMissedOnOpen = true;
Check(Policies.DailyDue(sched, new DateTime(2026, 12, 31, 12, 0, 0), justOpened: true), "missed on open");

var scheduled = new ScheduledTask { Text = "test", Time = "09:00" };
Check(scheduled.Due(new DateTime(2026, 12, 31, 9, 0, 30), false, false), "scheduled task due in minute");
Check(scheduled.Due(new DateTime(2026, 12, 31, 9, 5, 0), false, false), "scheduled task due after delayed tick while running");
Check(!scheduled.Due(new DateTime(2026, 12, 31, 8, 59, 0), false, false), "scheduled task not early");
Check(!scheduled.Due(new DateTime(2026, 12, 31, 9, 5, 0), true, false), "missed task not caught up on startup by default");
Check(scheduled.Due(new DateTime(2026, 12, 31, 9, 5, 0), true, true), "missed task caught up on startup when enabled");


// Voice safety: mic gate, half-duplex, dedupe (feedback-loop fix).
var mic = new MicSessionGate();
Check(mic.State == MicSessionState.Off && !mic.IsActive, "mic off at startup");
Check(mic.TryBeginStart(out var gen1), "mic press starts");
Check(!mic.TryBeginStart(out _), "second press cannot spawn second session");
Check(mic.TryBeginStop(out var stopGen), "stop during starting");
Check(!mic.MarkStarted(gen1), "late start cannot resurrect listening");
Check(!mic.IsCurrent(gen1), "stopped generation not current");
mic.MarkStopped(stopGen);
Check(mic.State == MicSessionState.Off, "mic off after stop");
Check(mic.TryBeginStart(out var gen2) && mic.MarkStarted(gen2), "mic restart after stop");
Check(mic.TryBeginStop(out var stop2), "mic press again stops");
mic.MarkStopped(stop2);
Check(!mic.TryBeginStop(out _), "stop idempotent when off");

var t0 = new DateTimeOffset(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);
var duplex = new HalfDuplexGate(); // echo setting OFF
Check(!duplex.ShouldDropMicFrame(t0), "mic open when model silent");
duplex.NoteModelAudio(48000, t0); // 1s of 24kHz PCM16
Check(duplex.ShouldDropMicFrame(t0.AddMilliseconds(500)), "mic dropped during playback (echo off)");
Check(duplex.ShouldIgnoreTranscript(t0.AddMilliseconds(900)), "echo transcript ignored");
Check(duplex.ShouldDropMicFrame(t0.AddMilliseconds(1700)), "mic dropped in 800ms tail");
Check(!duplex.ShouldDropMicFrame(t0.AddMilliseconds(1900)), "mic reopens after tail");
duplex.NoteModelAudio(48000, t0.AddSeconds(5));
duplex.NoteModelAudio(48000, t0.AddSeconds(5)); // queued back-to-back = 2s
Check(duplex.ShouldDropMicFrame(t0.AddSeconds(6.5)), "queued chunks extend mute");
var duplexEcho = new HalfDuplexGate { EchoSettingOn = true };
duplexEcho.NoteModelAudio(48000, t0);
Check(duplexEcho.ShouldDropMicFrame(t0.AddMilliseconds(2100)), "echo on = longer tail");
Check(!duplexEcho.ShouldDropMicFrame(t0.AddMilliseconds(2300)), "echo tail ends");
var duplexBuf = new HalfDuplexGate();
Check(duplexBuf.ShouldDropMicFrame(t0, bufferedBytes: 48000), "buffered playback mutes mic");

var now = t0;
var dedupe = new CommandDedupe(() => now);
Check(dedupe.TryClaimTranscript("افتح المفكرة"), "transcript first");
Check(!dedupe.TryClaimTranscript("افتح المفكره."), "same transcript 10s deduped");
now = t0.AddSeconds(11);
Check(dedupe.TryClaimTranscript("افتح المفكرة"), "transcript again after 10s");
Check(dedupe.TryClaimOpenApp("notepad"), "open notepad first");
Check(!dedupe.TryClaimOpenApp("Notepad"), "open same app 15s deduped");
now = now.AddSeconds(14);
Check(!dedupe.TryClaimOpenApp("notepad"), "open still deduped at 14s");
now = now.AddSeconds(2);
Check(dedupe.TryClaimOpenApp("notepad"), "open again after 15s");
Check(dedupe.TryClaimToolCall("call-1", "open_app", "المفكرة"), "tool call first");
Check(!dedupe.TryClaimToolCall("call-1", "scroll", "down"), "tool call id deduped");
Check(!dedupe.TryClaimToolCall("call-2", "open_app", "المفكرة"), "same tool call 10s deduped");
Check(dedupe.TryClaimToolCall("call-3", "scroll", "down"), "different tool call allowed");
Check(!dedupe.TryClaimTranscript(""), "empty transcript never executes");


// v7: provider detection, search guard, close-without-save, repeat feedback, file search.
Check(ProviderDetect.Detect("AIzaSyExample").Id == "gemini" && ProviderDetect.Detect("AIzaSyExample").Supported, "detect gemini");
Check(ProviderDetect.Detect("sk-ant-api03-x").Id == "anthropic", "detect anthropic before openai");
Check(ProviderDetect.Detect("sk-proj-x").Id == "openai", "detect openai");
Check(ProviderDetect.Detect("sk-or-v1-x").Id == "openrouter", "detect openrouter before openai");
Check(ProviderDetect.Detect("gsk_x").Id == "groq" && !ProviderDetect.Detect("gsk_x").Supported, "detect groq unsupported");
Check(ProviderDetect.Detect("xai-x").Id == "xai", "detect xai");
Check(ProviderDetect.Detect("whatever").Id == "unknown", "detect unknown");

Check(!DirectTools.SearchExplicitlyRequested("افتح المفكرة"), "search not explicit for app");
Check(DirectTools.SearchExplicitlyRequested("ابحث في يوتيوب عن قرية العجائب"), "search explicit youtube");
Check(DirectTools.Parse("search", new Dictionary<string,string>{{"query","notepad"}}, out var serr, "افتح المفكرة") is null
    && serr.Contains("desktop"), "search banned for desktop request");
Check(DirectTools.Parse("search", new Dictionary<string,string>{{"query","x"}}, out _, "ابحث عن x في جوجل") is not null,
    "search allowed when explicit");
Check(DirectTools.Parse("list_windows", new Dictionary<string,string>(), out _) is not null, "list_windows tool");
Check(DirectTools.Parse("open_file", new Dictionary<string,string>{{"name","تقرير"}}, out _)?.Text == "تقرير", "open_file tool");
Check(DirectTools.Parse("close_window", new Dictionary<string,string>{{"without_save","true"}}, out _)?.Mode == "without_save",
    "close_window without_save");
Check(DirectTools.Parse("press_keys", new Dictionary<string,string>{{"keys","alt+f4"}}, out _, "اغلق المفكرة بدون حفظ") is not null,
    "alt+f4 allowed on explicit close");
Check(DirectTools.Parse("press_keys", new Dictionary<string,string>{{"keys","alt+f4"}}, out _, "اكتب اسحاق") is null,
    "alt+f4 banned without close request");

Check(CloseWorkflow.IsDontSaveLabel("Don't Save"), "dont save en");
Check(CloseWorkflow.IsDontSaveLabel("عدم الحفظ"), "dont save ar");
Check(CloseWorkflow.IsDontSaveLabel("Ne pas enregistrer"), "dont save fr");
Check(!CloseWorkflow.IsDontSaveLabel("حفظ"), "save is not dont-save");
Check(CloseWorkflow.HasCloseWithoutSaveIntent("اخرج من المفكرة بدون حفظ"), "close without save intent ar");
Check(FastCommands.TryParse("اغلق بدون حفظ")?.Action == FastAction.CloseWithoutSave, "fast close without save");
Check(FastCommands.TryParse("close without saving")?.Action == FastAction.CloseWithoutSave, "fast close without save en");

g = new ActionGates();
Check(g.Check(new DesktopAction("click", X: 500, Y: 500), "اضغط", true).Allowed, "repeat first ok");
var rep = g.Check(new DesktopAction("click", X: 500, Y: 500), "اضغط", true);
Check(!rep.Allowed && !rep.EndTurn && rep.Reason == "repeat_action_feedback" && !g.Ended,
    "repeat is feedback not stall");
Check(g.Check(new DesktopAction("click", X: 600, Y: 600), "اضغط", true).Allowed,
    "different step after repeat feedback");
g = new ActionGates();
g.Check(new DesktopAction("wait"), "x", true);
g.Check(new DesktopAction("wait"), "x", true);
g.Check(new DesktopAction("wait"), "x", true);
Check(!g.Check(new DesktopAction("wait"), "x", true).Allowed && g.Ended, "repeat cap ends");

Check(FileSearch.Score("تقرير الحرب.docx", "تقرير الحرب") == 100, "file score exact");
Check(FileSearch.Score("my report final.pdf", "report") >= 60, "file score contains");
Check(FileSearch.Score("photo.png", "report") == 0, "file score none");
Check(new AppSettings().RecordShortcut == "ctrl+space", "record shortcut default");
Check(!new AppSettings().SilentMode, "silent mode default off");
Check(new AppSettings().CapsuleAlwaysOnTop, "capsule always-on-top default on");


// v9: create file/folder (GUI workflow), gate shape feedback, dedupe retry.
var createReq = FileOps.TryParseCreate("سوي ملف على سطح المكتب وسميه اسحاق");
Check(createReq is { IsFolder: false, Name: "اسحاق", Location: "desktop" }, "create file ar desktop");
createReq = FileOps.TryParseCreate("انشئ مجلد اسمه مشاريع في المستندات");
Check(createReq is { IsFolder: true, Name: "مشاريع", Location: "documents" }, "create folder ar documents");
createReq = FileOps.TryParseCreate("اعمل ملف اسمه تقرير على سطح المكتب واكتب فيه مرحبا بالعالم");
Check(createReq is { Name: "تقرير", Content: "مرحبا بالعالم" }, "create file with content ar");
createReq = FileOps.TryParseCreate("create a file on the desktop named isaac");
Check(createReq is { IsFolder: false, Name: "isaac", Location: "desktop" }, "create file en");
createReq = FileOps.TryParseCreate("make a folder named Projects in downloads");
Check(createReq is { IsFolder: true, Name: "Projects", Location: "downloads" }, "create folder en downloads");
Check(FileOps.TryParseCreate("سوي ملف على سطح المكتب") is null, "create without name not guessed");
Check(FileOps.TryParseCreate("افتح المفكرة") is null, "open is not create");
Check(FastCommands.TryParse("سوي ملف على سطح المكتب وسميه اسحاق")?.Action == FastAction.CreateFile,
    "fast create file phrase");
Check(FastCommands.TryParse("انشئ مجلد اسمه مشاريع")?.Action == FastAction.CreateFolder,
    "fast create folder phrase");
Check(Router.Decide("سوي ملف على سطح المكتب وسميه اسحاق").Kind == RouteKind.FastLocal,
    "route create fast");

Check(FileOps.SanitizeName("اسحاق") == "اسحاق", "sanitize keeps arabic");
Check(FileOps.SanitizeName(@"..\evil.txt") == "evil.txt", "sanitize strips path traversal");
Check(FileOps.SanitizeName("a/b:c*.txt") == "a b c .txt", "sanitize invalid chars");
Check(FileOps.SanitizeName("CON") == "CON_", "sanitize reserved name");
Check(FileOps.SanitizeName("   ") == "", "sanitize empty");
Check(FileOps.EnsureFileExtension("اسحاق") == "اسحاق.txt", "default txt extension");
Check(FileOps.EnsureFileExtension("notes.md") == "notes.md", "explicit extension kept");
var existing = new HashSet<string> { "اسحاق.txt", "اسحاق (2).txt" };
Check(FileOps.UniqueName("اسحاق.txt", existing.Contains) == "اسحاق (3).txt", "unique name suffix");
Check(FileOps.UniqueName("جديد.txt", existing.Contains) == "جديد.txt", "unique name free");
Check(FileOps.NormalizeLocation("سطح المكتب") == "desktop", "location ar desktop");
Check(FileOps.NormalizeLocation("") == "desktop", "location default desktop");
Check(FileOps.NormalizeLocation("moon") == "", "location unknown rejected");
Check(CreateMenuLabels.Matches("جديد", CreateMenuLabels.New), "menu new ar");
Check(CreateMenuLabels.Matches("مستند نصي", CreateMenuLabels.TextDocument), "menu text document ar");
Check(!CreateMenuLabels.Matches("Rich Text Document", CreateMenuLabels.TextDocument),
    "rich text is not text document");
Check(CreateMenuLabels.Matches("Folder", CreateMenuLabels.Folder), "menu folder en");

var createCall = DirectTools.Parse("create_file",
    new Dictionary<string,string>{{"name","اسحاق"},{"location","desktop"}}, out _);
Check(createCall is { Text: "اسحاق.txt", Location: "desktop" }, "create_file tool default txt");
Check(DirectTools.Parse("create_folder",
    new Dictionary<string,string>{{"name","مشاريع"},{"location","المستندات"}}, out _) is
    { Text: "مشاريع", Location: "documents" }, "create_folder tool ar location");
Check(DirectTools.Parse("create_file",
    new Dictionary<string,string>{{"name","x"},{"location","moon"}}, out _) is null,
    "create_file bad location refused");
Check(DirectTools.Parse("open_file",
    new Dictionary<string,string>{{"name","اسحاق"}}, out var cerr,
    "سوي ملف على سطح المكتب وسميه اسحاق") is null && cerr.Contains("create_file"),
    "open_file banned for create request");
Check(DirectTools.Parse("rename_file",
    new Dictionary<string,string>{{"name","اسحاق"},{"new_name","محمد"}}, out _) is
    { Text: "اسحاق", Target: "محمد" }, "rename_file tool");
Check(DirectTools.Parse("move_file",
    new Dictionary<string,string>{{"name","اسحاق.txt"},{"to_location","documents"}}, out _) is
    { Target: "documents" }, "move_file tool");
Check(DirectTools.Parse("move_file",
    new Dictionary<string,string>{{"name","اسحاق.txt"}}, out _) is null,
    "move_file needs destination");

// Shape errors: corrective feedback, no state pollution, retry works.
g = new ActionGates();
var tooLong = Enumerable.Range(0, 6)
    .Select(i => new DesktopAction("wait", Note: i.ToString())).ToArray();
batch = g.CheckBatch(tooLong, "سوي ملف", true);
Check(!batch.Allowed && !batch.EndTurn && batch.Reason == "batch_too_long" && !g.Ended,
    "batch_too_long is feedback not end");
Check(g.CheckBatch(new[] { new DesktopAction("wait") }, "سوي ملف", true).Allowed,
    "retry after batch_too_long works");
g = new ActionGates();
batch = g.CheckBatch(new[]
{
    new DesktopAction("click", X: 500, Y: 500),
    new DesktopAction("done", Note: "created"),
}, "سوي ملف", true);
Check(!batch.Allowed && !batch.EndTurn && batch.Reason == "done_must_be_alone" && !g.Ended,
    "done_must_be_alone is feedback not end");
batch = g.CheckBatch(new[] { new DesktopAction("done", Note: "created") }, "سوي ملف", true);
Check(batch.Allowed && batch.EndTurn, "done alone after feedback works");
Check(ActionGates.ShapeFeedback("batch_too_long").Contains("at most 5"), "shape feedback text");
g = new ActionGates();
batch = g.CheckBatch(new[]
{
    new DesktopAction("create_file", Text: "اسحاق.txt", App: "desktop"),
}, "سوي ملف على سطح المكتب وسميه اسحاق", true);
Check(batch.Allowed && batch.Actions.Count == 1, "deep create_file action allowed");

// Dedupe: failure releases the claim, success keeps it.
now = t0;
var dedupe2 = new CommandDedupe(() => now);
Check(dedupe2.TryClaimToolCall("d1", "delegate_task", "سوي ملف"), "delegate first");
Check(!dedupe2.TryClaimToolCall("d2", "delegate_task", "سوي ملف"), "delegate duplicate blocked");
dedupe2.ReleaseToolCall("d1", "delegate_task", "سوي ملف");
Check(dedupe2.TryClaimToolCall("d1", "delegate_task", "سوي ملف"),
    "delegate retry after failure allowed (same id)");
Check(dedupe2.TryClaimCreate(false, "desktop", "اسحاق.txt"), "create claim first");
Check(!dedupe2.TryClaimCreate(false, "desktop", "اسحاق.txt"), "create duplicate blocked");
dedupe2.ReleaseCreate(false, "desktop", "اسحاق.txt");
Check(dedupe2.TryClaimCreate(false, "desktop", "اسحاق.txt"), "create retry after failure");
Check(CommandDedupe.IsFailureOutcome("Stopped: repeat_action_cap", true), "delegate stopped is failure");
Check(CommandDedupe.IsFailureOutcome("Timed out before finishing.", true), "delegate timeout is failure");
Check(!CommandDedupe.IsFailureOutcome("Done.", true), "delegate done is success");
Check(CommandDedupe.IsFailureOutcome("failed: no control", false), "direct failed is failure");
Check(!CommandDedupe.IsFailureOutcome("done: created file", false), "direct done is success");
Check(CommandDedupe.IsFailureOutcome("opened Word but no window yet", false),
    "direct unverified is retryable");


// v10: double-create identity, menu labels, app search, informational tools.
Check(FileOps.TryParseCreate("سوي ملف على سطح المكتب وسميه اسحاق واحفظه")?.Name == "اسحاق",
    "create name strips واحفظه");
Check(FileOps.CleanCreateName("اسحاق واحفظه.txt") == "اسحاق.txt", "clean name before ext");
Check(FileOps.CleanCreateName("notes save it.txt") == "notes.txt", "clean name save it");
Check(FileOps.CreateClaimKey(false, "desktop", "اسحاق واحفظه.txt") ==
      FileOps.CreateClaimKey(false, "desktop", "إسحاق.txt"),
    "create claim hamza/ext/save collide");
Check(FileOps.CreateClaimKey(true, "desktop", "إسحاق واحفظه") ==
      FileOps.CreateClaimKey(true, "سطح المكتب", "اسحاق"),
    "folder claim location/name collide");
var dedupe3 = new CommandDedupe(() => now);
Check(dedupe3.TryClaimCreate(false, "desktop", "اسحاق واحفظه.txt"), "fast create claim");
Check(!dedupe3.TryClaimCreate(false, "desktop", "إسحاق.txt"), "model create duplicate blocked");
Check(CreateMenuLabels.Matches("مستند نصي جديد", CreateMenuLabels.TextDocument), "menu ar new text doc");
Check(CreateMenuLabels.Matches("Text Document (.txt)", CreateMenuLabels.TextDocument), "menu text doc ext");
Check(!CreateMenuLabels.Matches("مستند نصي منسق", CreateMenuLabels.TextDocument), "rich ar not text doc");
Check(AppSearch.Score("Visual Studio Code", "visual studio") >= 80, "app score contains");
Check(AppSearch.Score("Notepad", "notepd") >= 60, "app score fuzzy");
var pick = AppSearch.Pick(new[] { "Chrome", "Chromium" }, "chrom");
Check(pick.Best is null && pick.Ambiguous.Count == 2, "app ambiguous listed");
pick = AppSearch.Pick(new[] { "Telegram", "Terminal" }, "telegram");
Check(pick.Best == "Telegram", "app exact pick");
Check(!CommandDedupe.IsFailureOutcome("done: open windows: Word", false), "list_windows success");
Check(!CommandDedupe.IsFailureOutcome("several apps match; ask", false), "several apps informational");
Check(CommandDedupe.IsFailureOutcome("failed: deep model call error (http: x)", true), "deep failed retryable");


// v11: exact menu matching (جديد must not match تراجع عن جديد).
Check(CreateMenuLabels.Matches("جديد", CreateMenuLabels.New), "menu exact new");
Check(!CreateMenuLabels.Matches("تراجع عن جديد", CreateMenuLabels.New),
    "undo-new is not New");
Check(!CreateMenuLabels.Matches("Undo Delete", CreateMenuLabels.Delete),
    "undo-delete is not Delete");
Check(CreateMenuLabels.Matches("حذف", CreateMenuLabels.Delete), "menu delete ar");
Check(CreateMenuLabels.Matches("&Delete", CreateMenuLabels.Delete),
    "menu accelerator stripped");
Check(CreateMenuLabels.Matches("Delete...", CreateMenuLabels.Delete),
    "menu ellipsis stripped");
Check(CreateMenuLabels.Matches("جديد…", CreateMenuLabels.New),
    "menu unicode ellipsis stripped");
Check(!CreateMenuLabels.Matches("جديد ملف", CreateMenuLabels.New),
    "short label never prefix-matches");
Check(!CreateMenuLabels.Matches("حذف نهائي", CreateMenuLabels.Delete),
    "delete label never prefix-matches");
Check(CreateMenuLabels.Matches("نعم", CreateMenuLabels.ConfirmYes), "confirm yes ar");

// v11: deep batch parser wrappers / defaults / truncation.
var parsedBatch = BatchParser.Parse(
    "[{\"actions\":[{\"kind\":\"click\",\"x\":500,\"y\":500,\"label\":\"حذف\"}]," +
    "\"expect\":{\"kind\":\"element_present\",\"value\":\"x\"}}]");
Check(parsedBatch is { Actions.Count: 1 } &&
      parsedBatch.Actions[0].Label == "حذف" &&
      parsedBatch.Expect.Value == "x", "batch array wrapper");
parsedBatch = BatchParser.Parse(
    "```json\n{\"actions\":[{\"kind\":\"wait\"}]}\n```");
Check(parsedBatch is { Actions.Count: 1 }, "batch code fence");
parsedBatch = BatchParser.Parse("[{\"kind\":\"press\",\"keys\":\"enter\"}," +
    "{\"kind\":\"done\",\"note\":\"ok\"}]");
Check(parsedBatch is { Actions.Count: 2 }, "batch bare action array");
parsedBatch = BatchParser.Parse(
    "{\"actions\":{\"action\":\"click\",\"x\":\"250\",\"y\":100.4,\"elementId\":\"7\"}}");
Check(parsedBatch is { Actions.Count: 1 } &&
      parsedBatch.Actions[0].X == 250 && parsedBatch.Actions[0].Y == 100 &&
      parsedBatch.Actions[0].ElementId == 7 &&
      parsedBatch.Actions[0].Effect == "none", "batch defaults + string numbers");
parsedBatch = BatchParser.Parse(
    "{\"actions\":[{\"kind\":\"click\",\"label\":\"جديد\"},{\"kind\":\"type\",\"text\":\"اسح");
Check(parsedBatch is { Actions.Count: 2 }, "batch truncated repaired");
Check(BatchParser.Parse("no json here") is null, "batch garbage rejected");
Check(BatchParser.Parse("{\"result\":{\"actions\":[{\"kind\":\"wait\"}]}}")
      is { Actions.Count: 1 }, "batch result wrapper");

// v11: delete parsing + tools + gates.
Check(FileOps.TryParseDelete("احذف مجلد اسحاق من سطح المكتب")
      is { IsFolder: true, Name: "اسحاق", Location: "desktop" },
    "delete folder ar");
Check(FileOps.TryParseDelete("احذف ملف اسمه تقرير من المستندات")
      is { IsFolder: false, Name: "تقرير", Location: "documents" },
    "delete file ar named");
Check(FileOps.TryParseDelete("delete the folder isaac from the desktop")
      is { IsFolder: true, Name: "isaac", Location: "desktop" },
    "delete folder en");
Check(FileOps.TryParseDelete("احذف المجلد") is null,
    "delete without name not guessed");
Check(FileOps.TryParseDelete("افتح المفكرة") is null, "open is not delete");
Check(FastCommands.TryParse("احذف مجلد اسحاق من سطح المكتب")?.Action
      == FastAction.DeleteFolder, "fast delete folder phrase");
Check(DirectTools.Parse("delete_folder",
    new Dictionary<string,string>{{"name","اسحاق"},{"location","desktop"}},
    out _, "احذف مجلد اسحاق من سطح المكتب") is { Text: "اسحاق" },
    "delete_folder tool with intent");
Check(DirectTools.Parse("delete_file",
    new Dictionary<string,string>{{"name","x.txt"}}, out _,
    "افتح المفكرة") is null, "delete tool needs explicit intent");
g = new ActionGates();
Check(!g.CheckBatch(new[]
    { new DesktopAction("delete_folder", Text: "اسحاق", App: "desktop") },
    "احذف مجلد اسحاق", approved: false).Allowed,
    "deep delete needs approval");
g = new ActionGates();
Check(g.CheckBatch(new[]
    { new DesktopAction("delete_folder", Text: "اسحاق", App: "desktop") },
    "احذف مجلد اسحاق", approved: true).Allowed,
    "deep delete approved with intent");

// v11: pointer tag truncation.
Check(PointerTag.Short("حذف") == "حذف", "pointer tag short kept");
Check(PointerTag.Short(new string('a', 60)).Length == PointerTag.MaxChars,
    "pointer tag truncated to 28");
Check(PointerTag.Short("  احذف   مجلد\nاسحاق  ") == "احذف مجلد اسحاق",
    "pointer tag whitespace collapsed");

// Compound: clause splitting + queue inputs.
var clauses = Compound.SplitClauses("افتح المفكرة ثم اكتب مرحبا وبعدين احفظ");
Check(clauses.Count == 3 && clauses[0].Contains("المفكرة") &&
      clauses[2].Contains("احفظ"), "compound ar then markers");
clauses = Compound.SplitClauses("open notepad then type hello and save");
Check(clauses.Count == 3, "compound en then/and");
clauses = Compound.SplitClauses("سوي مجلد على سطح المكتب وسميه اسحاق واحذف ملف تقرير من سطح المكتب");
Check(clauses.Count == 2 && clauses[1].StartsWith("احذف"),
    "compound attached و verb");
Check(Compound.SplitClauses("سوي ملف اسمه بحث وتطوير").Count == 1,
    "compound و inside name not split");
Check(Compound.SplitClauses("افتح المفكرة").Count == 1, "single not compound");
Check(Compound.IsCompound("اغلق النافذة ثم افتح الكروم"), "compound detected");
Check(Compound.SubgoalPrompt(Compound.SplitClauses(
    "افتح المفكرة ثم احفظ")).Contains("ALL subgoals"),
    "compound subgoal prompt");
Check(Router.Decide("افتح المفكرة ثم كبر النافذة").Kind == RouteKind.FastLocal ||
      Compound.SplitClauses("افتح المفكرة ثم كبر النافذة").All(c =>
          Router.Decide(c).Kind == RouteKind.FastLocal),
    "compound clauses each fast");

// v12: delete resolve / parse variants / app title variants.
Check(FileOps.MatchItemName("إسحاق",
    new[] { "اسحاق واحفظه.txt", "تقرير.txt" }) == "اسحاق واحفظه.txt",
    "delete resolve hamza+save suffix");
Check(FileOps.MatchItemName("اسحاق",
    new[] { "اسحاق.txt", "إسحاق" }) is null,
    "delete resolve ambiguous not guessed");
Check(FileOps.MatchItemName("تقرير", new[] { "تقرير.txt" }) == "تقرير.txt",
    "delete resolve extension");
Check(FileOps.TryParseDelete("حذف مجلد اسحاق من سطح المكتب") is not null,
    "delete parse حذف verb");
Check(FileOps.TryParseDelete("احذف لي ملف تقرير من سطح المكتب") is not null,
    "delete parse احذف لي");
Check(FileOps.TryParseDelete("لو سمحت احذف مجلد اسحاق") is not null,
    "delete parse please prefix");
Check(AppTitleMatch.Matches("Untitled - Notepad", "المفكرة", "notepad"),
    "open verify notepad en title");
Check(AppTitleMatch.Matches("بدون عنوان - المفكرة", "notepad", "notepad"),
    "open verify notepad ar title");
Check(!AppTitleMatch.Matches("Google Chrome", "المفكرة", "notepad"),
    "open verify wrong window rejected");
Check(AppTitleMatch.Matches("Document1 - Word", "الوورد", "winword"),
    "open verify word title");

// v13 capture quality: native by default, no 1280 downscale blur.
Check(new AppSettings().CaptureMaxWidth == 0, "capture native default");
Check(new AppSettings().JpegQuality == 85, "capture quality 85 default");
Check(CaptureSizing.TargetSize(1366, 768, 0) == (1366, 768),
    "capture 1366 native unchanged");
Check(CaptureSizing.TargetSize(1920, 1080, 0) == (1920, 1080),
    "capture 1920 native unchanged");
Check(CaptureSizing.TargetSize(3840, 2160, 0) == (1920, 1080),
    "capture 4k capped at 1920");
Check(CaptureSizing.TargetSize(1366, 768, 1280) == (1280, 720),
    "capture explicit width honored");
Check(CaptureSizing.ClampQuality(200) == 100 &&
      CaptureSizing.ClampQuality(0) == 1, "capture quality clamped");
var legacy = new AppSettings { CaptureMaxWidth = 1280, JpegQuality = 75 };
Check(CaptureSizing.MigrateLegacyDefaults(legacy) &&
      legacy.CaptureMaxWidth == 0 && legacy.JpegQuality == 85,
    "capture legacy defaults migrated");
var custom = new AppSettings { CaptureMaxWidth = 1024, JpegQuality = 60 };
Check(!CaptureSizing.MigrateLegacyDefaults(custom) &&
      custom.CaptureMaxWidth == 1024 && custom.JpegQuality == 60,
    "capture custom values kept");

// v15 startup smoke: old settings.json with explicit nulls.
var nullSettings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
    "{\"UiLanguage\":null,\"Theme\":null,\"PointerColor\":null,\"StopShortcut\":null,\"RecordShortcut\":null,\"LiveModel\":null,\"SilenceMs\":-5}")!.Normalize();
Check(nullSettings.UiLanguage == "ar" && nullSettings.Theme == "dunes" &&
      nullSettings.PointerColor == "#FFB423" &&
      nullSettings.StopShortcut == "ctrl+shift+s" &&
      nullSettings.RecordShortcut == "ctrl+space" &&
      nullSettings.LiveModel.Length > 0 && nullSettings.SilenceMs >= 50,
    "startup null settings normalized");
Check(new AppSettings().Normalize().CapsuleAlwaysOnTop,
    "startup capsule always on top default");
var visual = new AppSettings { ThemeOpacity = -20, ThemeBlur = 80, ThemeBrightness = 5 }.Normalize();
Check(visual.ThemeOpacity == 30 && visual.ThemeBlur == 48 && visual.ThemeBrightness == 25,
    "theme glass and brightness values clamped");
var visualNulls = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
    "{\"ThemeBackground\":null,\"CustomThemeBackgroundPath\":null}")!.Normalize();
Check(visualNulls.ThemeBackground == "anime-cinematic" && visualNulls.CustomThemeBackgroundPath == "",
    "theme background null values normalized");


// v16 delete cross-location: requested first, then Desktop,
// Documents, Downloads; ambiguity stops the search; exact full name
// beats core duplicates, added-extension does not.
Check(FileOps.DeleteSearchOrder("desktop")
      .SequenceEqual(new[] { "desktop", "documents", "downloads" }),
    "delete search order desktop");
Check(FileOps.DeleteSearchOrder("downloads")
      .SequenceEqual(new[] { "downloads", "desktop", "documents" }),
    "delete search order requested first");
Check(FileOps.DeleteSearchOrder("home")
      .SequenceEqual(new[] { "home", "desktop", "documents", "downloads" }),
    "delete search order home then fallbacks");
Check(FileOps.DeleteSearchOrder("")
      .SequenceEqual(new[] { "desktop", "documents", "downloads" }),
    "delete search order empty defaults desktop");
Check(FileOps.DeleteSearchOrder("nowhere")
      .SequenceEqual(new[] { "desktop", "documents", "downloads" }),
    "delete search order unknown defaults desktop");

{
    // rocket.txt: not on desktop, in downloads (the v15 log miss).
    var asked = new List<string>();
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "rocket.txt", "desktop", location =>
        {
            asked.Add(location);
            return location switch
            {
                "desktop" => new[] { "notes.txt", "photo.png" },
                "documents" => new[] { "report.docx" },
                "downloads" => new[] { "rocket.txt", "setup.exe" },
                _ => Array.Empty<string>(),
            };
        });
    Check(hit.Found && hit.Location == "downloads" &&
          hit.ItemName == "rocket.txt" && hit.FoundElsewhere &&
          hit.SearchedLocations.SequenceEqual(
              new[] { "desktop", "documents", "downloads" }) &&
          asked.SequenceEqual(hit.SearchedLocations),
        "delete rocket.txt found in downloads after desktop miss");
}
{
    // A copy in the requested folder wins; later folders never read.
    var asked = new List<string>();
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "rocket.txt", "downloads", location =>
        {
            asked.Add(location);
            return new[] { "rocket.txt" };
        });
    Check(hit.Found && hit.Location == "downloads" &&
          !hit.FoundElsewhere && asked.Count == 1,
        "delete requested copy wins, no wider search");
}
{
    // Documents is checked before Downloads.
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "rocket", "desktop", location => location switch
        {
            "documents" => new[] { "rocket.txt" },
            "downloads" => new[] { "rocket.txt" },
            _ => Array.Empty<string>(),
        });
    Check(hit.Location == "documents" && hit.ItemName == "rocket.txt",
        "delete documents before downloads, extension core match");
}
{
    // Ambiguous in the requested folder: stop, never delete the
    // same-named copy in Downloads instead.
    var asked = new List<string>();
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "اسحاق", "desktop", location =>
        {
            asked.Add(location);
            return location == "desktop"
                ? new[] { "اسحاق.txt", "إسحاق" }
                : new[] { "اسحاق.txt" };
        });
    Check(!hit.Found && hit.Ambiguous && asked.Count == 1,
        "delete ambiguous requested folder stops search");
}
{
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "ghost.txt", "desktop", _ => new[] { "other.txt" });
    Check(!hit.Found && !hit.Ambiguous &&
          hit.SearchedLocations.Count == 3,
        "delete nowhere searched all three");
}
Check(FileOps.MatchItemNameDetailed("rocket.txt",
        new[] { "rocket.txt", "rocket" }).Kind
      == FileOps.DeleteMatchKind.Unique,
    "delete exact full name beats core duplicate");
Check(FileOps.MatchItemNameDetailed("rocket",
        new[] { "rocket.txt", "rocket.md" }).Kind
      == FileOps.DeleteMatchKind.Ambiguous,
    "delete extension variants ambiguous");
Check(FileOps.MatchItemNameDetailed("rocket",
        new[] { "other.txt" }).Kind == FileOps.DeleteMatchKind.None,
    "delete match none");

// Delete extension rule: a requested extension is binding —
// rocket.txt must never match rocket.bbmodel (downloads log bug).
Check(FileOps.MatchItemNameDetailed("rocket.txt",
        new[] { "rocket.bbmodel" }).Kind == FileOps.DeleteMatchKind.None,
    "delete rocket.txt does not match rocket.bbmodel");
Check(FileOps.MatchItemName("rocket.txt",
        new[] { "rocket.bbmodel", "rocket.txt" }) == "rocket.txt",
    "delete rocket.txt picks same extension over bbmodel");
Check(FileOps.MatchItemNameDetailed("rocket.txt",
        new[] { "rocket" }).Kind == FileOps.DeleteMatchKind.None,
    "delete rocket.txt does not match bare rocket");
Check(FileOps.MatchItemName("إسحاق.txt",
        new[] { "اسحاق.TXT" }) == "اسحاق.TXT",
    "delete extension match case-insensitive");
Check(FileOps.MatchItemName("archive.tar.gz",
        new[] { "archive.tar.bbmodel" }) is null &&
      FileOps.MatchItemName("archive.tar.gz",
        new[] { "archive.tar.gz" }) == "archive.tar.gz",
    "delete multi-dot extension binding");
// No extension requested: unique any-extension still matches,
// several stay ambiguous (kept behaviour).
Check(FileOps.MatchItemName("rocket",
        new[] { "rocket.bbmodel" }) == "rocket.bbmodel",
    "delete no-extension unique any extension");
Check(FileOps.MatchItemNameDetailed("rocket",
        new[] { "rocket.bbmodel", "rocket.txt" }).Kind
      == FileOps.DeleteMatchKind.Ambiguous,
    "delete no-extension variants ambiguous");
// Explicit any-extension overrides the named extension.
Check(FileOps.MatchItemName("rocket.txt بأي امتداد",
        new[] { "rocket.bbmodel" }) == "rocket.bbmodel",
    "delete any-extension said aloud matches bbmodel");
Check(FileOps.MatchItemNameDetailed("rocket.txt بأي امتداد",
        new[] { "rocket.bbmodel", "rocket.txt" }).Kind
      == FileOps.DeleteMatchKind.Ambiguous,
    "delete any-extension variants ambiguous");
Check(FileOps.MatchItemName("rocket.*",
        new[] { "rocket.bbmodel" }) == "rocket.bbmodel" &&
      FileOps.MatchItemName("archive.tar.*",
        new[] { "archive.tar.gz" }) == "archive.tar.gz",
    "delete wildcard extension matches");
{
    // The reported case end-to-end: rocket.txt asked on desktop,
    // only rocket.bbmodel in downloads -> not found, nothing deleted.
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "rocket.txt", "desktop", location => location switch
        {
            "downloads" => new[] { "rocket.bbmodel" },
            _ => Array.Empty<string>(),
        });
    Check(!hit.Found && !hit.Ambiguous &&
          hit.SearchedLocations.Count == 3,
        "delete rocket.txt vs downloads bbmodel not found");
    hit = FileOps.ResolveDeleteAcrossLocations(
        "rocket.txt", "desktop", location => location switch
        {
            "downloads" => new[] { "rocket.bbmodel", "rocket.txt" },
            _ => Array.Empty<string>(),
        });
    Check(hit.Found && hit.Location == "downloads" &&
          hit.ItemName == "rocket.txt",
        "delete rocket.txt found beside bbmodel in downloads");
}

// Delete name parsing: تبع/الملف/ملف/المجلد filler at either end.
Check(FileOps.CleanDeleteName("تبع إسحاق واحفظه") == "إسحاق واحفظه",
    "delete clean تبع prefix keeps واحفظه core");
Check(FileOps.CleanDeleteName("الملف تبع rocket.txt") == "rocket.txt",
    "delete clean الملف تبع prefix");
Check(FileOps.CleanDeleteName("rocket.txt الملف") == "rocket.txt",
    "delete clean الملف suffix");
Check(FileOps.CleanDeleteName("المجلد تبع مشروع") == "مشروع",
    "delete clean المجلد تبع prefix");
Check(FileOps.CleanDeleteName("ملف") == "ملف",
    "delete clean bare filler kept for rejection");
Check(FileOps.CleanDeleteName("rocket.txt بأي امتداد") == "rocket.*",
    "delete clean any-extension marker");
Check(FileOps.TryParseDelete("احذف الملف تبع إسحاق واحفظه")?.Name
      == "إسحاق واحفظه",
    "delete parse الملف تبع name");
Check(FileOps.TryParseDelete("احذف تبع إسحاق واحفظه الملف")?.Name
      == "إسحاق واحفظه",
    "delete parse تبع prefix الملف suffix");
Check(FileOps.TryParseDelete("احذف المجلد تبع مشروع") is
      { IsFolder: true, Name: "مشروع" },
    "delete parse المجلد تبع folder");
Check(FileOps.TryParseDelete("احذف مشروع المجلد") is
      { IsFolder: true, Name: "مشروع" },
    "delete parse المجلد suffix folder");
Check(FileOps.TryParseDelete("احذف ملف تبع rocket.txt من التنزيلات") is
      { IsFolder: false, Name: "rocket.txt", Location: "downloads" },
    "delete parse تبع rocket.txt downloads");
Check(FileOps.MatchItemName("تبع إسحاق واحفظه",
        new[] { "اسحاق واحفظه.txt", "اسحاق.txt" })
      == "اسحاق واحفظه.txt",
    "delete explicit واحفظه picks literal core");
Check(FileOps.MatchItemName("الملف تبع rocket.txt",
        new[] { "rocket.bbmodel" }) is null,
    "delete filler plus extension mismatch none");

// Delete timing budget: wall-clock caps, total under 5s, delete-key
// wait capped at 2s polling 50ms, recycle reserve protected.
Check(DeleteBudget.TotalMs < 5000 &&
      DeleteBudget.DeleteKeyWaitMs == 2000 &&
      DeleteBudget.PollMs == 50,
    "delete budget total under 5s, delete_key 2s, poll 50ms");
Check(DeleteBudget.WaitCapMs(0, DeleteBudget.DeleteKeyWaitMs) == 2000,
    "delete budget delete_key full cap when fresh");
Check(DeleteBudget.WaitCapMs(3000, DeleteBudget.DeleteKeyWaitMs) == 800,
    "delete budget delete_key shrinks to keep recycle reserve");
Check(DeleteBudget.WaitCapMs(4500, DeleteBudget.DeleteKeyWaitMs) == 0 &&
      DeleteBudget.WaitCapMs(10000, DeleteBudget.ConfirmWaitMs) == 0,
    "delete budget exhausted stage skipped");
Check(DeleteBudget.WaitCapMs(1000, DeleteBudget.ConfirmWaitMs) == 1000 &&
      DeleteBudget.WaitCapMs(0, DeleteBudget.MenuWaitMs) == 800,
    "delete budget confirm and menu caps");
Check(DeleteBudget.RemainingMs(0) == DeleteBudget.TotalMs &&
      DeleteBudget.RemainingMs(99999) == 0,
    "delete budget remaining clamped");


// Deep app-open redirect: icon double-click on a known app becomes
// open_app resolution; folders/files/generic verbs do not.
var bbDouble = new DesktopAction("double", Label: "Blockbench");
Check(DeepOpenPolicy.CandidateAppName(bbDouble) == "Blockbench",
    "deep open candidate blockbench");
Check(DeepOpenPolicy.ShouldAttemptResolve(bbDouble, "Blockbench",
        "DesktopIcon", desktopForeground: false),
    "deep open double desktop icon resolves");
Check(DeepOpenPolicy.ShouldAttemptResolve(
        new DesktopAction("click", Label: "Blockbench"),
        "Blockbench", "DesktopIcon", desktopForeground: false),
    "deep open click desktop icon resolves");
Check(!DeepOpenPolicy.ShouldAttemptResolve(
        new DesktopAction("click", Label: "Blockbench"),
        "Blockbench", "Button", desktopForeground: false),
    "deep open in-app click not hijacked");
Check(DeepOpenPolicy.ShouldAttemptResolve(bbDouble, "Blockbench",
        null, desktopForeground: true),
    "deep open double on desktop resolves");
Check(!DeepOpenPolicy.ShouldAttemptResolve(bbDouble, "Blockbench",
        "ListItem", desktopForeground: false),
    "deep open double inside app not hijacked");
Check(DeepOpenPolicy.ShouldAttemptResolve(
        new DesktopAction("double", Label: "المفكرة"),
        "المفكرة", null, desktopForeground: false),
    "deep open known alias double resolves");
Check(DeepOpenPolicy.CandidateAppName(
        new DesktopAction("click", Label: "Save", App: "Blockbench"))
      is null,
    "deep open generic save label not candidate");
Check(DeepOpenPolicy.CandidateAppName(
        new DesktopAction("right", Label: "Blockbench")) is null,
    "deep open right-click never redirects");
Check(DeepOpenPolicy.CandidateAppName(
        new DesktopAction("double", Label: "Blockbench",
            Effect: "delete")) is null,
    "deep open destructive double never redirects");
Check(DeepOpenPolicy.CleanAppName("Blockbench.lnk") == "Blockbench" &&
      DeepOpenPolicy.CleanAppName("Blockbench - Shortcut") == "Blockbench",
    "deep open clean shortcut label");
Check(DeepOpenPolicy.CandidateAppName(
        new DesktopAction("double", ElementId: 7), "Blockbench")
      == "Blockbench",
    "deep open candidate from element name");
Check(DeepOpenPolicy.CandidateAppName(
        new DesktopAction("double", Label: "model.bbmodel")) is null,
    "deep open file label not candidate");
Check(DeepOpenPolicy.IsKnownResolution("start_menu",
        @"C:\Users\x\Desktop\Blockbench.lnk") &&
      DeepOpenPolicy.IsKnownResolution("alias", "notepad") &&
      DeepOpenPolicy.IsKnownResolution("registry", @"C:\bb.exe") &&
      DeepOpenPolicy.IsKnownResolution("path", @"C:\bb.exe"),
    "deep open known resolution sources");
Check(!DeepOpenPolicy.IsKnownResolution("shell", "love") &&
      !DeepOpenPolicy.IsKnownResolution("start_menu", null),
    "deep open shell fallback is not known (love folder)");
Check(DeepOpenPolicy.AttemptKey("Blockbench.lnk") ==
      DeepOpenPolicy.AttemptKey("blockbench"),
    "deep open attempt key name-based not coords");

// Foreground verification after open/double: mismatch stops, never
// repeats; pending while loading; desktop = unverified.
Check(OpenVerify.Classify("Blockbench", "Blockbench",
        "Blockbench", false, new[] { "Blockbench" },
        pollExpired: false) == OpenVerifyStatus.Verified,
    "open verify foreground match");
Check(OpenVerify.Classify("Blockbench", "Blockbench",
        "love", false, new[] { "love" },
        pollExpired: false) == OpenVerifyStatus.Pending,
    "open verify pending while loading");
Check(OpenVerify.Classify("Blockbench", "Blockbench",
        "love", false, new[] { "love" },
        pollExpired: true) == OpenVerifyStatus.Mismatch,
    "open verify explorer love is mismatch");
Check(OpenVerify.Classify("Blockbench", "Blockbench",
        "", true, Array.Empty<string>(),
        pollExpired: true) == OpenVerifyStatus.Unverified,
    "open verify desktop is unverified");
Check(OpenVerify.MatchingWindow("Blockbench", "Blockbench",
        new[] { "love", "Untitled - Blockbench" })
      == "Untitled - Blockbench",
    "open verify matching background window found");
Check(AppTitleMatch.Matches("Home", "الملفات", "explorer"),
    "open verify explorer home title");

// Desktop icon bounds: ListView client coords + client origin once;
// rect/position disagreement discards the rect.
Check(DesktopIconBounds.Choose((1216, 665, 90, 105), (1230, 670),
        (90, 105), 0, 0) == (1216, 665, 90, 105),
    "icon bounds origin zero unchanged");
Check(DesktopIconBounds.Choose((1216, 665, 90, 105), (1230, 670),
        (90, 105), 100, 50) == (1316, 715, 90, 105),
    "icon bounds client origin added once");
Check(DesktopIconBounds.Choose((1216, 665, 90, 105), (400, 200),
        (90, 105), 0, 0) == (400, 200, 90, 105),
    "icon bounds torn rect falls back to position");
Check(DesktopIconBounds.Choose(null, (1230, 670), (90, 105), 10, 20)
      == (1240, 690, 90, 105),
    "icon bounds position plus spacing");
Check(DesktopIconBounds.Choose((1216, 665, 90, 105), null,
        (90, 105), 0, 0) == (1216, 665, 90, 105),
    "icon bounds rect only");
Check(DesktopIconBounds.Choose(null, null, (90, 105), 0, 0)
      == (0, 0, 0, 0),
    "icon bounds none is zero-size name-only");
Check(DesktopIconBounds.Choose((0, 0, 0, 0), null, (90, 105), 0, 0)
      == (0, 0, 0, 0),
    "icon bounds empty rect rejected");

// Compound step outcome classification for the result log line.
Check(Compound.StepStatus("done: created folder") == "ok" &&
      Compound.StepStatus("Done.") == "ok",
    "compound step ok");
Check(Compound.StepStatus("failed: no window") == "failed" &&
      Compound.StepStatus("") == "failed",
    "compound step failed");
Check(Compound.StepStatus(
        "Stopped: expected \"Blockbench\" in the foreground")
      == "stopped" &&
      Compound.StepStatus("Timed out before finishing.") == "stopped",
    "compound step stopped reported then queue proceeds");

// Headless text mode: pure arg parsing, command-file lines, outcome
// classification (exit code). No args / unknown-only args = GUI.
Check(HeadlessArgs.Parse(null) is null, "headless no args is gui");
Check(HeadlessArgs.Parse(Array.Empty<string>()) is null,
    "headless empty args is gui");
Check(HeadlessArgs.Parse(new[] { "--whatever" }) is null,
    "headless unknown-only args is gui");
{
    var o = HeadlessArgs.Parse(new[] { "--command", "افتح المفكرة" });
    Check(o is { Error: null, Yes: false, CommandsFile: null } &&
          o.Commands.SequenceEqual(new[] { "افتح المفكرة" }),
        "headless single command");
}
{
    var o = HeadlessArgs.Parse(new[] { "--yes", "--command=افتح المفكرة" });
    Check(o is { Error: null, Yes: true } &&
          o.Commands.SequenceEqual(new[] { "افتح المفكرة" }),
        "headless inline value and yes");
}
{
    var o = HeadlessArgs.Parse(new[]
        { "--command", "a", "--commands", "list.txt", "--yes" });
    Check(o is { Error: null, Yes: true, CommandsFile: "list.txt" } &&
          o.Commands.SequenceEqual(new[] { "a" }),
        "headless command plus commands file");
}
Check(HeadlessArgs.Parse(new[] { "--commands=list.txt" })
        is { Error: null, CommandsFile: "list.txt" },
    "headless commands file inline");
Check(HeadlessArgs.Parse(new[] { "--COMMAND", "x" }) is { Error: null },
    "headless flags case-insensitive");
Check(HeadlessArgs.Parse(new[] { "--command" })?.Error is not null,
    "headless command missing value");
Check(HeadlessArgs.Parse(new[] { "--command", "--yes" })?.Error is not null,
    "headless command value is not a flag");
Check(HeadlessArgs.Parse(new[] { "--command", "  " })?.Error is not null,
    "headless command blank");
Check(HeadlessArgs.Parse(new[] { "--commands" })?.Error is not null,
    "headless commands missing file");
Check(HeadlessArgs.Parse(new[] { "--yes" })?.Error is not null,
    "headless yes alone needs a command");
Check(HeadlessArgs.Parse(new[] { "--command", "x", "--bogus" })
        ?.Error is not null,
    "headless unknown arg with command is error");
Check(HeadlessArgs.Parse(new[] { "--command", "x", "stray" })
        ?.Error is not null,
    "headless stray positional is error");
Check(HeadlessArgs.ParseCommandLines(new[]
        { "# comment", "", "  افتح المفكرة  ", "   # indented", "اكتب #tag" })
      .SequenceEqual(new[] { "افتح المفكرة", "اكتب #tag" }),
    "headless command lines comments and blanks");
Check(HeadlessArgs.ParseCommandLines(null).Count == 0 &&
      HeadlessArgs.ParseCommandLines(new[] { "# only" }).Count == 0,
    "headless command lines empty");
Check(HeadlessArgs.IsSuccess("done: OpenApp"), "headless success done");
Check(HeadlessArgs.IsSuccess("changed=[title] unchanged=[]"),
    "headless success deep note");
Check(!HeadlessArgs.IsSuccess("failed: OpenApp") &&
      !HeadlessArgs.IsSuccess("") && !HeadlessArgs.IsSuccess(null),
    "headless failure failed and empty");
Check(!HeadlessArgs.IsSuccess("done: OpenApp failed: delete not approved"),
    "headless compound one failed clause fails all");
Check(!HeadlessArgs.IsSuccess("Stopped: user did not approve this task.") &&
      !HeadlessArgs.IsSuccess("Timed out before finishing.") &&
      !HeadlessArgs.IsSuccess("Gemini API key is not set (Settings > Models)."),
    "headless failure deep stopped timeout nokey");
Check(!HeadlessArgs.IsSuccess(
        "press ● and ask by voice, or type a desktop task"),
    "headless failure nothing executed hint");


// v18: typed/headless never Live; fast aliases from headless test2.
Check(Router.Decide("افتح جوجل كروم", typed: true).Kind == RouteKind.FastLocal, "v18 chrome fast");
Check(FastCommands.TryParse("افتح جوجل كروم")?.Argument == "chrome", "v18 google chrome alias");
Check(FastCommands.TryParse("افتح الكروم")?.Argument == "chrome", "v18 chrome alias");
Check(FastCommands.TryParse("افتح تبويب جديد")?.Action == FastAction.NewTab, "v18 open new tab");
Check(FastCommands.TryParse("ارجع للخلف")?.Action == FastAction.Back, "v18 back phrase");
Check(Router.Decide("ارسم دائرة", typed: true).Kind == RouteKind.DeepAgent, "v18 draw deep typed");
Check(Router.Decide("وش مكتوب قدامي؟", typed: true).Kind == RouteKind.DeepAgent, "v18 typed question deep");
Check(Router.Decide("شيء مجهول تماما", typed: true).Kind == RouteKind.DeepAgent, "v18 typed unknown deep");
Check(Router.Decide("شيء مجهول تماما").Kind == RouteKind.LiveConversation, "v18 voice unknown live");
Check(FastCommands.TryParse("افتح مجلد مشاريع") is { Action: FastAction.OpenFile, Argument: "مشاريع", Location: "folder" }, "v18 open folder");
Check(FastCommands.TryParse("افتح ملف تقرير") is { Action: FastAction.OpenFile, Location: "file" }, "v18 open file");
Check(FastCommands.TryParse("اغلق الحاسبة") is { Action: FastAction.CloseApp, Argument: "calc" }, "v18 close calculator");
Check(FastCommands.TryParse("سكر الكروم") is { Action: FastAction.CloseApp, Argument: "chrome" }, "v18 close chrome dialect");
Check(FastCommands.TryParse("افتح الحاسبة")?.Argument == "calc", "v18 calculator alias normalized");
Check(FastCommands.TryParse("افتح الرسام")?.Argument == "mspaint", "v18 paint alias");
Check(AppTitleMatch.Matches("Untitled - Paint", "mspaint", "mspaint"), "v18 paint title verify");
Check(AppTitleMatch.Matches("Calculator", "calc", "calc"), "v18 calculator title verify");
{
    var batch2 = BatchParser.Parse("{\"actions\":[{\"kind\":\"drag\",\"x\":500,\"y\":500,\"x2\":600,\"y2\":500,\"shape\":\"circle\"}]}");
    Check(batch2 is not null && batch2.Actions[0] is { Kind: "drag", X2: 600, Shape: "circle" }, "v18 drag parse");
    var gates = new ActionGates();
    Check(gates.CheckBatch(batch2!.Actions, "ارسم دائرة", true).Allowed, "v18 drag gate ok");
    Check(!new ActionGates().CheckBatch(
        new[] { new DesktopAction("drag", X: 5, Y: 5, X2: 5, Y2: 5) },
        "ارسم", true).Allowed, "v18 drag no distance blocked");
}


// v19: direct site search, never deep wander; compound search stays deep.
Check(FastCommands.TryParse("ابحث في يوتيوب عن قرية العجائب") is
    { Action: FastAction.SearchWeb, Argument: "قرية العجائب", Location: "youtube" },
    "v19 youtube search ar");
Check(FastCommands.TryParse("ابحث عن قرية العجائب في يوتيوب") is
    { Action: FastAction.SearchWeb, Argument: "قرية العجائب", Location: "youtube" },
    "v19 youtube search ar reversed");
Check(FastCommands.TryParse("search youtube for village of wonders") is
    { Action: FastAction.SearchWeb, Location: "youtube" }, "v19 youtube search en");
Check(FastCommands.TryParse("ابحث عن الطقس") is
    { Action: FastAction.SearchWeb, Location: "google" }, "v19 plain search google");
Check(FastCommands.TryParse("ابحث في github عن aeropilot") is
    { Action: FastAction.SearchWeb, Location: "github" }, "v19 github search");
Check(Router.Decide("ابحث في يوتيوب عن قرية العجائب", typed: true).Kind
    == RouteKind.FastLocal, "v19 search route fast");
Check(FastCommands.TryParse("ابحث عن قرية العجائب واشترك فيها") is null,
    "v19 search+subscribe not plain search");
Check(FastCommands.TryParse("ابحث عن ملف تقرير") is null,
    "v19 local file search not web");
Check(DirectTools.SearchUrl("قرية العجائب", "youtube")
    .StartsWith("https://www.youtube.com/results?search_query="),
    "v19 youtube results url");

// v20: UWP frame close targets, Paint already-open, Settings launch.
Check(AppTitleMatch.ProcessMatches("SystemSettings", "ms-settings:", "ms-settings:"), "v20 settings process match");
Check(AppTitleMatch.Matches("الإعدادات", "ms-settings:", "ms-settings:"), "v20 settings title ar");
Check(AppTitleMatch.Matches("Settings", "الإعدادات", "ms-settings:"), "v20 settings title en");
Check(AppTitleMatch.ProcessMatches("mspaint", "الرسام ثلاثي", "الرسام ثلاثي"), "v20 paint3d process match");
Check(AppTitleMatch.ProcessMatches("PaintStudio", "paint 3d", "paint 3d"), "v20 paintstudio process");
Check(AppTitleMatch.Matches("", "الرسام ثلاثي", "mspaint") == false, "v20 empty title no title match");
Check(FastCommands.TryParse("افتح الرسام ثلاثي")?.Argument == "mspaint", "v20 paint3d alias");
Check(FastCommands.TryParse("افتح الإعدادات")?.Argument == "ms-settings:", "v20 settings alias");
Check(AppTitleMatch.ProcessMatches("CalculatorApp", "calc", "calc"), "v20 calculator process");

// v21: Settings title «إعدادات» (no ال) + English app names fast.
Check(AppTitleMatch.Matches("إعدادات", "ms-settings:", "ms-settings:"), "v21 settings title no-al");
Check(AppTitleMatch.Matches("اعدادات", "الإعدادات", "ms-settings:"), "v21 settings title bare");
Check(AppTitleMatch.Matches("إعدادات", "settings", "ms-settings:"), "v21 settings title en name");
Check(AppTitleMatch.ProcessMatches("SystemSettings", "إعدادات", "ms-settings:"), "v21 systemsettings process ar");
Check(FastCommands.TryParse("افتح إعدادات")?.Argument == "ms-settings:", "v21 settings alias no-al");
Check(FastCommands.TryParse("افتح Blockbench") is
    { Action: FastAction.OpenApp, Argument: "blockbench" }, "v21 open blockbench fast");
Check(FastCommands.TryParse("open Blockbench")?.Action == FastAction.OpenApp, "v21 open blockbench en");
Check(FastCommands.TryParse("افتح Visual Studio Code") is
    { Action: FastAction.OpenApp, Argument: "visual studio code" }, "v21 open vscode fast");
Check(FastCommands.TryParse("شغل CapCut")?.Action == FastAction.OpenApp, "v21 open capcut fast");
Check(FastCommands.TryParse("اغلق Blockbench") is
    { Action: FastAction.CloseApp, Argument: "blockbench" }, "v21 close blockbench fast");
Check(FastCommands.TryParse("افتح قناة أبو الصادق") is null, "v21 unknown arabic stays deep");
Check(FastCommands.TryParse("open the door") is null, "v21 open door not app");
Check(Router.Decide("افتح Blockbench", typed: true).Kind == RouteKind.FastLocal, "v21 blockbench route fast");


// v22: direct typing, explorer/downloads fast, 429 wait, menu label.
Check(FastCommands.TryParse("اكتب اختبار مركب") is
    { Action: FastAction.TypeText, Argument: "اختبار مركب" }, "v22 type ar fast");
Check(FastCommands.TryParse("اكتب مرحبا من ايروفاست في المفكرة") is
    { Action: FastAction.TypeText, Argument: "مرحبا من ايروفاست", Location: "المفكرة" },
    "v22 type in notepad target");
Check(FastCommands.TryParse("type hello world") is
    { Action: FastAction.TypeText, Argument: "hello world" }, "v22 type en fast");
Check(FastCommands.TryParse("اكتب رسالة اعتذار") is null, "v22 compose message stays deep");
Check(FastCommands.TryParse("اكتب كود بايثون") is null, "v22 compose code stays deep");
Check(Router.Decide("اكتب اختبار مركب", typed: true).Kind == RouteKind.FastLocal,
    "v22 type route fast");
Check(FastCommands.TryParse("افتح مستكشف الملفات") is
    { Action: FastAction.OpenApp, Argument: "explorer" }, "v22 explorer ar fast");
Check(FastCommands.TryParse("روح لمجلد التنزيلات") is
    { Action: FastAction.OpenKnownFolder, Argument: "downloads" }, "v22 downloads go fast");
Check(FastCommands.TryParse("افتح مجلد التنزيلات") is
    { Action: FastAction.OpenKnownFolder, Argument: "downloads" }, "v22 downloads open fast");
Check(FastCommands.TryParse("افتح مجلد مشاريع") is
    { Action: FastAction.OpenFile, Location: "folder" }, "v22 unknown folder still search");
Check(RateLimitRetry.ParseDelayMs(
    "{\"error\":{\"details\":[{\"retryDelay\":\"39s\"}]}}") == 40000,
    "v22 429 retryDelay parse");
Check(RateLimitRetry.ParseDelayMs("Please retry in 32.7s.") == 33700,
    "v22 429 retry-in parse");
Check(RateLimitRetry.ParseDelayMs("no delay here") is null, "v22 429 no delay null");
Check(RateLimitRetry.ParseDelayMs("\"retryDelay\": \"600s\"")
    == RateLimitRetry.MaxWaitMs, "v22 429 wait capped");
Check(CreateMenuLabels.Matches("مستند نص", CreateMenuLabels.TextDocument),
    "v22 menu مستند نص matches");
Check(!CreateMenuLabels.Matches("مستند نص منسق", CreateMenuLabels.TextDocument),
    "v22 menu rich text rejected");

// v23: fast shortcuts (AR/EN/FR), done locally, no model.
Check(FastCommands.TryParse("بدل النافذة") is
    { Action: FastAction.PressKeys, Argument: "alt+tab" }, "v23 switch window ar");
Check(FastCommands.TryParse("switch window")?.Argument == "alt+tab", "v23 switch en");
Check(FastCommands.TryParse("change de fenêtre")?.Argument == "alt+tab", "v23 switch fr");
Check(FastCommands.TryParse("انسخ")?.Argument == "ctrl+c", "v23 copy ar");
Check(FastCommands.TryParse("copy")?.Argument == "ctrl+c", "v23 copy en");
Check(FastCommands.TryParse("copier")?.Argument == "ctrl+c", "v23 copy fr");
Check(FastCommands.TryParse("الصق")?.Argument == "ctrl+v", "v23 paste ar");
Check(FastCommands.TryParse("paste")?.Argument == "ctrl+v", "v23 paste en");
Check(FastCommands.TryParse("coller")?.Argument == "ctrl+v", "v23 paste fr");
Check(FastCommands.TryParse("قص")?.Argument == "ctrl+x", "v23 cut ar");
Check(FastCommands.TryParse("cut")?.Argument == "ctrl+x", "v23 cut en");
Check(FastCommands.TryParse("couper")?.Argument == "ctrl+x", "v23 cut fr");
Check(FastCommands.TryParse("تراجع")?.Argument == "ctrl+z", "v23 undo ar");
Check(FastCommands.TryParse("undo")?.Argument == "ctrl+z", "v23 undo en");
Check(FastCommands.TryParse("annuler")?.Argument == "ctrl+z", "v23 undo fr");
Check(FastCommands.TryParse("إعادة")?.Argument == "ctrl+y", "v23 redo ar");
Check(FastCommands.TryParse("redo")?.Argument == "ctrl+y", "v23 redo en");
Check(FastCommands.TryParse("rétablir")?.Argument == "ctrl+y", "v23 redo fr");
Check(FastCommands.TryParse("حدد الكل")?.Argument == "ctrl+a", "v23 select all ar");
Check(FastCommands.TryParse("select all")?.Argument == "ctrl+a", "v23 select all en");
Check(FastCommands.TryParse("tout sélectionner")?.Argument == "ctrl+a", "v23 select all fr");
Check(FastCommands.TryParse("احفظ")?.Action == FastAction.Save, "v23 save ar ctrl+s");
Check(FastCommands.TryParse("ابحث")?.Argument == "ctrl+f", "v23 find ar bare");
Check(FastCommands.TryParse("find")?.Argument == "ctrl+f", "v23 find en");
Check(FastCommands.TryParse("recherche")?.Argument == "ctrl+f", "v23 find fr");
Check(FastCommands.TryParse("جديد")?.Argument == "ctrl+n", "v23 new ar bare");
Check(FastCommands.TryParse("new")?.Argument == "ctrl+n", "v23 new en");
Check(FastCommands.TryParse("nouveau")?.Argument == "ctrl+n", "v23 new fr");
Check(FastCommands.TryParse("اطبع")?.Argument == "ctrl+p", "v23 print ar");
Check(FastCommands.TryParse("print")?.Argument == "ctrl+p", "v23 print en");
Check(FastCommands.TryParse("imprimer")?.Argument == "ctrl+p", "v23 print fr");
Check(Router.Decide("انسخ", typed: true).Kind == RouteKind.FastLocal, "v23 copy route fast");
Check(Router.Decide("بدل النافذة", typed: true).Kind == RouteKind.FastLocal, "v23 switch route fast");
// Guards: longer intents keep their own routes.
Check(FastCommands.TryParse("ابحث في يوتيوب عن قرية العجائب")?.Action
    == FastAction.SearchWeb, "v23 search youtube still web");
Check(FastCommands.TryParse("تبويب جديد")?.Action == FastAction.NewTab, "v23 new tab still ctrl+t");
Check(FastCommands.TryParse("مستند جديد")?.Action == FastAction.NewDocument, "v23 new doc still");
Check(FastCommands.TryParse("انسخ الملف الى التنزيلات") is null, "v23 copy file not shortcut");


// v24 draw state machine: colour -> drag, no toggle wandering.
{
    var d = new DrawTaskState("ارسم دائرة حمراء في الرسام");
    Check(d.IsDraw && d.Color == "red" && d.Shape == "circle" &&
        d.Phase == DrawPhase.NeedColor, "v24 draw parse red circle");
    Check(d.Validate(new[] {
        new DesktopAction("click", Label: "أحمر"),
        new DesktopAction("drag", X: 500, Y: 500, X2: 600, Y2: 500, Shape: "circle"),
    }) is null, "v24 draw colour+drag one batch allowed");
    Check(d.Validate(new[] {
        new DesktopAction("click", Label: "أحمر"),
        new DesktopAction("click", Label: "أداة الدائرة"),
    }) is not null, "v24 draw tool click after colour rejected");
    Check(d.Validate(new[] {
        new DesktopAction("drag", X: 500, Y: 500, X2: 600, Y2: 500, Shape: "circle"),
    }) is not null, "v24 draw drag before colour rejected");
    d.Observe(new[] { new DesktopAction("click", Label: "اللون الأحمر") },
        new[] { true });
    Check(d.Phase == DrawPhase.NeedDrag, "v24 draw colour ok -> need_drag");
    Check(d.Validate(new[] {
        new DesktopAction("click", Label: "طريقة العرض ثلاثية الأبعاد"),
    }) is not null, "v24 draw 3d toggle after colour rejected");
    Check(d.Validate(new[] {
        new DesktopAction("click", Label: "أحمر"),
    }) is not null, "v24 draw re-click colour rejected");
    Check(d.Validate(new[] {
        new DesktopAction("drag", X: 500, Y: 500, X2: 600, Y2: 500, Shape: ""),
    }) is not null, "v24 draw line drag for circle rejected");
    Check(d.Validate(new[] {
        new DesktopAction("drag", X: 500, Y: 500, X2: 600, Y2: 500, Shape: "circle"),
    }) is null, "v24 draw circle drag allowed");
    d.Observe(new[] {
        new DesktopAction("drag", X: 500, Y: 500, X2: 600, Y2: 500, Shape: "circle"),
    }, new[] { true });
    Check(d.Phase == DrawPhase.Drawn, "v24 draw drag ok -> drawn");
    Check(d.Validate(new[] { new DesktopAction("done") }) is null,
        "v24 draw done after drawn allowed");
}
{
    // Colour grounding fails twice -> drag anyway, never loop.
    var d = new DrawTaskState("draw a blue circle");
    Check(d.Color == "blue" && d.Phase == DrawPhase.NeedColor,
        "v24 draw parse blue en");
    d.Observe(new[] { new DesktopAction("click", Label: "Blue") },
        new[] { false });
    Check(d.Phase == DrawPhase.NeedColor, "v24 draw colour fail1 stays");
    d.Observe(new[] { new DesktopAction("click", Label: "Blue") },
        new[] { false });
    Check(d.Phase == DrawPhase.NeedDrag, "v24 draw colour fail2 -> drag");
}
{
    var d = new DrawTaskState("ارسم دائرة");
    Check(d.IsDraw && d.Color == "" && d.Phase == DrawPhase.NeedDrag,
        "v24 draw no colour straight to drag");
    var n = new DrawTaskState("افتح المفكرة");
    Check(!n.IsDraw && n.Validate(new[] {
        new DesktopAction("click", Label: "أي شيء") }) is null,
        "v24 non-draw untouched");
}

// v24 delete safety: candidates listed, kind enforced, casing.
{
    var m = FileOps.MatchItemNameFull("rocket",
        new[] { "rocket.txt", "rocket.md", "other.txt" });
    Check(m.Kind == FileOps.DeleteMatchKind.Ambiguous &&
        m.Candidates.Count == 2 &&
        m.Candidates.Contains("rocket.txt") &&
        m.Candidates.Contains("rocket.md"),
        "v24 delete ambiguous lists candidates");
    var hit = FileOps.ResolveDeleteAcrossLocations(
        "rocket", "desktop", isFolder: false,
        location => new[] { ("rocket.txt", false), ("rocket.md", false) });
    Check(hit.Ambiguous && hit.Candidates.Count == 2,
        "v24 delete ambiguous candidates across locations");
    // delete_file must not resolve to a same-named folder.
    var kindHit = FileOps.ResolveDeleteAcrossLocations(
        "مشروع", "desktop", isFolder: false,
        location => location == "desktop"
            ? new[] { ("مشروع", true) }
            : Array.Empty<(string, bool)>());
    Check(!kindHit.Found, "v24 delete file ignores same-name folder");
    var folderHit = FileOps.ResolveDeleteAcrossLocations(
        "مشروع", "desktop", isFolder: true,
        location => location == "desktop"
            ? new[] { ("مشروع", true), ("مشروع.txt", false) }
            : Array.Empty<(string, bool)>());
    Check(folderHit.Found && folderHit.ItemName == "مشروع",
        "v24 delete folder picks folder not file");
    Check(FileOps.MatchItemNameDetailed("rocket.txt",
        new[] { "rocket.bbmodel", "rocket (2).txt" }).Kind
        == FileOps.DeleteMatchKind.None,
        "v24 delete similar names no match");
}
{
    var settings = new AppSettings();
    Check(Policies.ApprovalRequired(settings,
        new[] { new DesktopAction("click", Effect: "Delete") }),
        "v24 approval effect casing Delete");
    Check(Policies.ApprovalRequired(settings,
        new[] { new DesktopAction("click", Effect: " SEND ") }),
        "v24 approval effect casing SEND");
}


// v25 draw root fix: Drawn+visible terminates in code, rejections
// convert/escalate, unquoted JSON keys repaired.
{
    // Exact v24 sequence: NeedColor rejected twice -> synthesis on
    // the 2nd; then colour+drag; Drawn+visible -> terminate, and a
    // repeated drag converts to done instead of another rejection.
    var d = new DrawTaskState("ارسم دائرة حمراء في الرسام");
    var junk = new[] { new DesktopAction("click", Label: "أداة الدائرة") };
    Check(d.Validate(junk) is not null && d.PhaseRejections == 1,
        "v25 needcolor rejection1 counted");
    Check(d.TryConvert(junk, out _) is null,
        "v25 needcolor rejection1 feedback only");
    Check(d.Validate(junk) is not null && d.PhaseRejections == 2,
        "v25 needcolor rejection2 counted");
    var synth = d.TryConvert(junk, out var note);
    Check(synth is { Count: 1 } && synth[0].Kind == "click" &&
        synth[0].Label == "أحمر" && note == "synth_colour_click" &&
        d.Validate(synth) is null,
        "v25 needcolor rejection2 synthesises arabic colour click");
    var both = new[] {
        new DesktopAction("click", Label: "أحمر"),
        new DesktopAction("drag", X: 500, Y: 500, X2: 600, Y2: 500,
            Shape: "circle") };
    Check(d.Validate(both) is null, "v25 colour+drag allowed");
    d.Observe(both, new[] { true, true }, visibleChange: true);
    Check(d.Phase == DrawPhase.Drawn && d.DrawnVisible &&
        d.ShouldTerminate, "v25 drawn+visible should terminate");
    var repeat = new[] { both[1] };
    Check(d.Validate(repeat) is not null, "v25 repeat drag rejected");
    var done = d.TryConvert(repeat, out note);
    Check(done is { Count: 1 } && done[0].Kind == "done" &&
        note == "drawn_to_done", "v25 repeat drag converts to done");
}
{
    // Drag buried in junk / before colour / wrong shape: extract
    // and repair immediately, no extra model round.
    var d = new DrawTaskState("draw a red circle");
    var dragOnly = new[] { new DesktopAction("drag",
        X: 500, Y: 500, X2: 600, Y2: 500, Shape: "") };
    Check(d.Validate(dragOnly) is not null, "v25 drag before colour rejected");
    var conv = d.TryConvert(dragOnly, out var note);
    Check(conv is { Count: 2 } && conv[0].Label == "red" &&
        conv[1].Shape == "circle" && note == "prepend_colour_click" &&
        d.Validate(conv) is null,
        "v25 drag-before-colour converts colour+fixed drag");
    d.Observe(conv!, new[] { true, false });
    Check(d.Phase == DrawPhase.NeedDrag && d.PhaseRejections == 0,
        "v25 colour ok advances and resets rejections");
    var junkDrag = new[] {
        new DesktopAction("click", Label: "3D view"),
        new DesktopAction("drag", X: 1, Y: 1, X2: 2, Y2: 2, Shape: "") };
    Check(d.Validate(junkDrag) is not null, "v25 needdrag junk rejected");
    conv = d.TryConvert(junkDrag, out note);
    Check(conv is { Count: 1 } && conv[0].Kind == "drag" &&
        conv[0].Shape == "circle" && note == "extract_drag",
        "v25 needdrag extracts drag and fixes shape");
    // Extracted drag failed to execute; next junk batch is the 2nd
    // rejection in phase -> synthesised centre drag.
    d.Observe(conv!, new[] { false });
    var click = new[] { new DesktopAction("click", Label: "أحمر") };
    d.Validate(click);
    conv = d.TryConvert(click, out note);
    Check(conv is { Count: 1 } && conv[0].Kind == "drag" &&
        conv[0].Shape == "circle" && note == "synth_drag" &&
        d.Validate(conv) is null,
        "v25 needdrag rejection2 synthesises drag");
    // Drag ok but NO visible change: not code-terminated.
    d.Observe(conv!, new[] { true }, visibleChange: false);
    Check(d.Phase == DrawPhase.Drawn && !d.ShouldTerminate,
        "v25 drawn without visible change does not terminate");
}
{
    // Unquoted keys / bare values (v24 batch_parse death: y unquoted).
    var b = BatchParser.Parse(
        "{actions:[{kind:\"drag\",x:500,y:500,x2:600,y2:500," +
        "shape:circle}],expect:{kind:element_present,value:\"x\"}}");
    Check(b is { Actions.Count: 1 } && b.Actions[0].Kind == "drag" &&
        b.Actions[0].Y == 500 && b.Actions[0].Shape == "circle" &&
        b.Expect.Value == "x", "v25 batch unquoted keys+bare values");
    b = BatchParser.Parse("{actions:[{kind:done,note:\"تم: خلاص, شكرا\"}]}");
    Check(b is { Actions.Count: 1 } && b.Actions[0].Kind == "done" &&
        b.Actions[0].Note.Contains("خلاص"),
        "v25 batch quoted arabic note untouched");
    b = BatchParser.Parse("[{kind:press,keys:ctrl+s},{kind:wait}]");
    Check(b is { Actions.Count: 2 } && b.Actions[0].Keys == "ctrl+s",
        "v25 batch bare keys value with plus");
    b = BatchParser.Parse("{actions:[{kind:\"click\",x:10,y:20");
    Check(b is { Actions.Count: 1 } && b.Actions[0].Y == 20,
        "v25 batch unquoted truncated repaired");
    Check(BatchParser.Parse("{actions:[{kind:\"wait\",ok:true}]}")
        is { Actions.Count: 1 }, "v25 batch true stays bare");
}


// ---- v26 hard tests: multi-part draw, Blockbench, Adobe ----
{
    // House: body (no colour), red roof, blue door — terminate only
    // after ALL parts, never after the first drag.
    var h = new DrawTaskState("draw a house with a red roof and a blue door");
    Check(h.IsDraw && h.Parts.Count == 3 &&
        h.Parts[0].Name == "body" && h.Parts[1].Color == "red" &&
        h.Parts[1].Shape == "triangle" && h.Parts[2].Color == "blue",
        "v26 house parses body/red roof/blue door");
    var ha = new DrawTaskState("ارسم بيت سقف أحمر وباب أزرق");
    Check(ha.Parts.Count == 3 && ha.Parts[1].Color == "red" &&
        ha.Parts[2].Color == "blue",
        "v26 arabic house parses roof/door colours");
    var bodyDrag = new[] { new DesktopAction("drag",
        X: 350, Y: 400, X2: 650, Y2: 700, Shape: "rectangle",
        Label: "body") };
    Check(h.Validate(bodyDrag) is null, "v26 body drag allowed first");
    Check(h.Validate(new[] { new DesktopAction("done") }) is not null,
        "v26 done before any part rejected");
    Check(h.Validate(new[] {
        new DesktopAction("click", Label: "blue"),
        new DesktopAction("drag", X: 1, Y: 1, X2: 2, Y2: 2,
            Shape: "rectangle", Label: "door") }) is not null,
        "v26 door colour before body/roof rejected");
    h.Observe(bodyDrag, new[] { true }, visibleChange: true);
    Check(!h.ShouldTerminate && h.CompletedParts == 1 &&
        h.Phase == DrawPhase.NeedColor && h.Color == "red",
        "v26 one part drawn does not terminate");
    var roof = new[] {
        new DesktopAction("click", Label: "red"),
        new DesktopAction("drag", X: 320, Y: 400, X2: 680, Y2: 250,
            Shape: "triangle", Label: "roof") };
    Check(h.Validate(roof) is null, "v26 roof colour+drag allowed");
    h.Observe(roof, new[] { true, true }, visibleChange: true);
    Check(!h.ShouldTerminate && h.CompletedParts == 2 &&
        h.Color == "blue", "v26 two parts still not terminate");
    var door = new[] {
        new DesktopAction("click", Label: "أزرق"),
        new DesktopAction("drag", X: 470, Y: 550, X2: 540, Y2: 700,
            Shape: "rectangle", Label: "door") };
    Check(h.Validate(door) is null, "v26 door colour+drag allowed");
    h.Observe(door, new[] { true, true }, visibleChange: true);
    var notBeforePixels = !h.ShouldTerminate;
    h.MarkPixelVerified();
    Check(notBeforePixels && h.Phase == DrawPhase.Drawn && h.ShouldTerminate,
        "v26 terminates only after all parts");
    // Full sequence in one batch validates.
    var h2 = new DrawTaskState("draw a house red roof blue door");
    var all = new[] {
        new DesktopAction("drag", X: 350, Y: 400, X2: 650, Y2: 700,
            Shape: "rectangle", Label: "body"),
        new DesktopAction("click", Label: "red"),
        new DesktopAction("drag", X: 320, Y: 400, X2: 680, Y2: 250,
            Shape: "triangle", Label: "roof"),
        new DesktopAction("click", Label: "blue"),
        new DesktopAction("drag", X: 470, Y: 550, X2: 540, Y2: 700,
            Shape: "rectangle", Label: "door") };
    Check(h2.Validate(all) is null, "v26 full house batch validates");
    h2.Observe(all, new[] { true, true, true, true, true },
        visibleChange: true);
    var h2WaitPixels = !h2.ShouldTerminate;
    h2.MarkPixelVerified();
    Check(h2WaitPixels && h2.ShouldTerminate, "v26 full batch observe terminates");
}
{
    // Blockbench rename+resize: parse, confirm guard, type guard,
    // done only on UIA name+size readback.
    var bb = new BlockbenchTaskState(
        "in Blockbench rename the cube to rocket and resize it to 16x16x16");
    Check(bb.IsEdit && bb.TargetName == "rocket" &&
        bb.TargetSize.SequenceEqual(new[] { 16.0, 16, 16 }),
        "v26 blockbench parses rocket 16x16x16");
    var bbAr = new BlockbenchTaskState(
        "في بلوك بانش سمي المكعب rocket وكبر حجمه");
    Check(bbAr.IsEdit && bbAr.TargetName == "rocket" &&
        bbAr.ResizeAsked, "v26 blockbench arabic parses");
    var noDialog = new List<BbElement> {
        new("cube", "TreeItem"), new("Confirm", "Text"),
        new("Size", "Text"), new("", "Edit", "8"),
        new("", "Edit", "8"), new("", "Edit", "8") };
    Check(bb.Validate(new DesktopAction("click", Label: "Confirm"),
            noDialog) is not null,
        "v26 confirm without exact UIA button refused");
    var dialog = new List<BbElement> {
        new("Confirm", "Button"), new("Cancel", "Button") };
    Check(bb.Validate(new DesktopAction("click", Label: "Confirm"),
            dialog) is null,
        "v26 confirm with exact UIA button allowed");
    Check(bb.Validate(new DesktopAction("type", Text: "rocket",
            Label: "Document"), noDialog) is not null,
        "v26 typing name into document refused");
    Check(bb.Validate(new DesktopAction("type", Text: "rocket",
            Label: "name"), noDialog) is null,
        "v26 typing name into name field allowed");
    Check(bb.Validate(new DesktopAction("type", Text: "16",
            Label: ""), noDialog) is not null,
        "v26 typing size number unlabelled refused");
    Check(!bb.Verified(noDialog), "v26 unverified before edit");
    var doneEls = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("rocket", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22),
        new("Size", "Text"),
        new("", "Edit", "16"), new("", "Edit", "16"),
        new("", "Edit", "16"), new("Position", "Text"),
        new("", "Edit", "0") };
    Check(bb.NameVerified(doneEls, 1366, 768) && bb.SizeVerified(doneEls) &&
        bb.Verified(doneEls, screenWidth: 1366, screenHeight: 768),
        "v26 verified from outliner name + size fields");
    var typedOnly = new List<BbElement> {
        new("cube", "TreeItem"), new("Size", "Text"),
        new("", "Edit", "16"), new("", "Edit", "16"),
        new("", "Edit", "16") };
    Check(!bb.Verified(typedOnly),
        "v26 size alone without name readback not done");
}
{
    // Adobe: aliases, catalog matching, exe pick, display names.
    Check(AdobeApps.Match("فوتوشوب")?.Canonical == "Adobe Photoshop" &&
        AdobeApps.Match("photoshop")?.Canonical == "Adobe Photoshop" &&
        AdobeApps.Match("اليستريتور")?.Canonical == "Adobe Illustrator" &&
        AdobeApps.Match("بريمير")?.Canonical == "Adobe Premiere Pro" &&
        AdobeApps.Match("افتر افكتس")?.Canonical == "Adobe After Effects" &&
        AdobeApps.Match("notepad") is null,
        "v26 adobe aliases arabic+english");
    var ps = AdobeApps.Match("photoshop")!;
    Check(AdobeApps.PickExe(ps, new[] {
            @"C:\Program Files\Adobe\Adobe Photoshop 2024\Photoshop.exe",
            @"C:\Program Files\Adobe\Adobe Photoshop 2025\Photoshop.exe",
            @"C:\Program Files\Adobe\Adobe Creative Cloud\Photoshop.exe",
        }) == @"C:\Program Files\Adobe\Adobe Photoshop 2025\Photoshop.exe",
        "v26 adobe pickexe newest product folder");
    var ae = AdobeApps.Match("after effects")!;
    Check(AdobeApps.PickExe(ae, new[] {
            @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\AfterFX.exe",
        }) is not null, "v26 afterfx support-files exe picked");
    Check(AdobeApps.DisplayNameMatches(ps, "Adobe Photoshop 2025") &&
        !AdobeApps.DisplayNameMatches(ps, "Adobe Creative Cloud") &&
        !AdobeApps.DisplayNameMatches(ps, "Adobe Illustrator 2025"),
        "v26 adobe display name matching");
    var fast = FastCommands.TryParse("افتح فوتوشوب");
    Check(fast is not null &&
        fast.Argument.Contains("Adobe Photoshop"),
        "v26 fast lane فوتوشوب -> Adobe Photoshop");
    fast = FastCommands.TryParse("open photoshop");
    Check(fast is not null &&
        fast.Argument.Contains("Adobe Photoshop"),
        "v26 fast lane photoshop -> Adobe Photoshop");
}


// ---- v27: house clitics, Blockbench compound, Office, CapCut ----
{
    // Exact log phrasing: بسقف/وباب must merge into template = 3.
    var h = new DrawTaskState(
        "افتح الرسام وارسم بيت بسقف أحمر وباب أزرق");
    Check(h.Parts.Count == 3 &&
        h.Parts.Select(p => p.Name).SequenceEqual(
            new[] { "body", "roof", "door" }) &&
        h.Parts[1].Color == "red" && h.Parts[2].Color == "blue",
        "v27 house clitics merge to 3 parts");
    var h2 = new DrawTaskState("ارسم بيت بالسقف الأحمر وبالباب الأزرق");
    Check(h2.Parts.Count == 3 && h2.Parts[1].Color == "red" &&
        h2.Parts[2].Color == "blue",
        "v27 house بال clitics merge");
    // Blockbench compound clause alone and full request.
    var bb = new BlockbenchTaskState(
        "سوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    Check(bb.IsEdit && bb.TargetName == "rocket" && bb.ResizeAsked,
        "v27 blockbench compound وسميه rocket وكبره");
    var bbFull = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    Check(bbFull.TargetName == "rocket" && bbFull.ResizeAsked,
        "v27 blockbench full request rocket");
    // Office aliases/catalog/pick/display.
    Check(KnownApps.Match("وورد")?.Canonical == "Microsoft Word" &&
        KnownApps.Match("اكسل")?.Canonical == "Microsoft Excel" &&
        KnownApps.Match("بوربوينت")?.Canonical ==
            "Microsoft PowerPoint" &&
        KnownApps.Match("اوتلوك")?.Canonical == "Microsoft Outlook" &&
        KnownApps.Match("ون نوت")?.Canonical == "Microsoft OneNote" &&
        KnownApps.Match("winword")?.Canonical == "Microsoft Word" &&
        KnownApps.Match("notepad") is null,
        "v27 office aliases arabic+english");
    var word = KnownApps.Match("word")!;
    Check(KnownApps.PickExe(word, new[] {
            @"C:\Program Files\Microsoft Office\Office15\WINWORD.EXE",
            @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE",
            @"C:\Program Files\SomeApp\WINWORD.EXE",
        }) == @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE",
        "v27 office pickexe root Office16 newest");
    Check(KnownApps.DisplayNameMatches(word, "Word") &&
        KnownApps.DisplayNameMatches(word, "Microsoft Word") &&
        !KnownApps.DisplayNameMatches(word, "Microsoft Office") &&
        !KnownApps.DisplayNameMatches(word, "Excel"),
        "v27 office display names");
    Check(FastCommands.TryParse("افتح وورد")?.Argument ==
            "Microsoft Word" &&
        FastCommands.TryParse("افتح اكسل")?.Argument ==
            "Microsoft Excel" &&
        FastCommands.TryParse("افتح بوربوينت")?.Argument ==
            "Microsoft PowerPoint" &&
        FastCommands.TryParse("open outlook")?.Argument ==
            "Microsoft Outlook",
        "v27 fast lane office canonical");
    // CapCut alias/resolver catalog.
    Check(KnownApps.Match("كاب كات")?.Canonical == "CapCut" &&
        KnownApps.Match("كابكات")?.Canonical == "CapCut" &&
        KnownApps.Match("capcut")?.SourceTag == "capcut",
        "v27 capcut aliases");
    var cc = KnownApps.Match("capcut")!;
    Check(KnownApps.PickExe(cc, new[] {
            @"C:\Users\x\AppData\Local\CapCut\Apps\7.5.0\CapCut.exe",
            @"C:\Users\x\AppData\Local\CapCut\Apps\8.1.0\CapCut.exe",
            @"C:\Temp\CapCut.exe",
        }) == @"C:\Users\x\AppData\Local\CapCut\Apps\8.1.0\CapCut.exe",
        "v27 capcut pickexe newest version folder");
    Check(FastCommands.TryParse("افتح كاب كات")?.Argument == "CapCut" &&
        FastCommands.TryParse("اغلق كابكات")?.Argument == "CapCut",
        "v27 fast lane capcut open/close");
    // CapCut edit policy: no unverified done.
    var edit = new CapCutTaskState(
        "افتح كاب كات وسوي مشروع جديد وضيف نص مرحبا وصدر الفيديو");
    Check(edit.IsEdit && edit.NewProjectAsked && edit.ExportAsked &&
        edit.TargetText == "مرحبا", "v27 capcut edit parses");
    Check(!new CapCutTaskState("افتح كاب كات").IsEdit,
        "v27 capcut plain open not edit");
    var baseline = new List<string> { "Home", "New project" };
    var els = new List<BbElement> {
        new("مرحبا", "Text"), new("Timeline", "Group") };
    Check(!edit.Verified(els, baseline),
        "v27 capcut not verified before mutation");
    edit.Observe(new[] { new DesktopAction("click",
        Label: "Text") }, new[] { true });
    Check(edit.Verified(els, baseline),
        "v27 capcut text readback verified");
    Check(edit.Validate(new DesktopAction("type", Text: "مرحبا",
            Label: "Document"), els) is not null &&
        edit.Validate(new DesktopAction("type", Text: "مرحبا",
            Label: "text"), els) is null &&
        edit.Validate(new DesktopAction("click", Label: "Confirm"),
            els) is not null,
        "v27 capcut type/confirm guards");
    var exp = new CapCutTaskState("في كاب كات صدر الفيديو");
    exp.Observe(new[] { new DesktopAction("click",
        Label: "Export") }, new[] { true });
    Check(!exp.Verified(new List<BbElement> {
            new("Exporting 50%", "Text") }, baseline) &&
        exp.Verified(new List<BbElement> {
            new("Export complete", "Text") }, baseline),
        "v27 capcut export only when complete");
}


{
    // v28 false success 1: Word/Excel "verified" against the
    // Microsoft Text Input Application window (first-token probe
    // "microsoft" + substring title match).
    Check(!AppTitleMatch.Matches(
            "Microsoft Text Input Application",
            "Microsoft Word", @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE") &&
        !AppTitleMatch.Matches(
            "Microsoft Text Input Application",
            "Microsoft Excel", @"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE") &&
        !AppTitleMatch.ProcessMatches("TextInputHost",
            "Microsoft Word", "WINWORD.EXE") &&
        !AppTitleMatch.ProcessMatches("TextInputHost",
            "Microsoft Excel", "EXCEL.EXE"),
        "v28 text input window never verifies office");
    Check(AppTitleMatch.Matches("Document1 - Word",
            "Microsoft Word", "WINWORD.EXE") &&
        AppTitleMatch.Matches("Book1 - Excel",
            "Microsoft Excel", "EXCEL.EXE") &&
        AppTitleMatch.ProcessMatches("WINWORD",
            "Microsoft Word", "WINWORD.EXE") &&
        AppTitleMatch.ProcessMatches("EXCEL",
            "Microsoft Excel", "EXCEL.EXE") &&
        !AppTitleMatch.ProcessMatches("EXCEL",
            "Microsoft Word", "WINWORD.EXE") &&
        !AppTitleMatch.Matches("Password Manager",
            "Microsoft Word", "WINWORD.EXE") &&
        !AppTitleMatch.Matches("Microsoft Edge",
            "Microsoft Word", "WINWORD.EXE"),
        "v28 office exact title/process only");
    // v28 false success 2: Blockbench press_done_accepted ended a
    // rename/resize task unverified. Generic done is forbidden
    // for every policy task, allowed otherwise.
    Check(!Policies.GenericDoneAllowed(false, true, false) &&
        !Policies.GenericDoneAllowed(false, false, true) &&
        !Policies.GenericDoneAllowed(true, false, false) &&
        Policies.GenericDoneAllowed(false, false, false) &&
        Policies.PolicyTaskActive(false, true, false),
        "v28 policy tasks refuse generic done");
    // v28 false success 3: وباب stripped و then root ب -> اب, house
    // had 4 parts with an uncoloured door. Exactly 3 parts now,
    // door blue, roof red, in both phrasings.
    var house = new DrawTaskState(
        "افتح الرسام وارسم بيت بسقف أحمر وباب أزرق");
    Check(house.Parts.Count == 3 &&
        house.Parts[0].Name == "body" &&
        house.Parts[1].Name == "roof" &&
        house.Parts[1].Color == "red" &&
        house.Parts[2].Name == "door" &&
        house.Parts[2].Color == "blue",
        "v28 house 3 parts door blue not اب");
    var house2 = new DrawTaskState(
        "ارسم بيت بالسقف الأحمر والباب الأزرق");
    Check(house2.Parts.Count == 3 &&
        house2.Parts[1].Color == "red" &&
        house2.Parts[2].Name == "door" &&
        house2.Parts[2].Color == "blue",
        "v28 house article clitics 3 parts");
}

// ---- v29: deterministic Blockbench workflow planning ----
{
    // Editor snapshot: splash chrome + outliner rows + Size fields.
    var editor = new List<BbElement> {
        new("File", "MenuItem", X: 10, Y: 0, Width: 40, Height: 20),
        // Outliner is the bottom panel (v34 gate: rows Y>=400).
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("group", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22),
        new("cube", "TreeItem", X: 36, Y: 570, Width: 164, Height: 22),
        new("Confirm", "Text", X: 900, Y: 600, Width: 60, Height: 16),
        new("Name", "Text", X: 1100, Y: 120, Width: 40, Height: 16),
        new("", "Edit", "cube", X: 1150, Y: 118, Width: 120, Height: 20),
        new("Size", "Text", X: 1100, Y: 160, Width: 40, Height: 16),
        new("", "Edit", "8", X: 1150, Y: 158, Width: 36, Height: 20),
        new("", "Edit", "8", X: 1190, Y: 158, Width: 36, Height: 20),
        new("", "Edit", "8", X: 1230, Y: 158, Width: 36, Height: 20),
        new("Position", "Text", X: 1100, Y: 190, Width: 60, Height: 16),
        new("", "Edit", "0", X: 1150, Y: 188, Width: 36, Height: 20),
    };
    Check(BlockbenchWorkflow.EditorOpen(editor),
        "v29 editor marker detected");
    Check(BlockbenchWorkflow.FindOutlinerElement(editor, "rocket", 1366)
            ?.Name == "cube",
        "v29 outliner cube preferred over group");
    var fields = BlockbenchWorkflow.FindSizeFields(editor);
    Check(fields.Count == 3 &&
        fields.All(f => f.Value == "8") && fields[0].CenterX == 1168,
        "v29 size fields are the 3 edits after Size, not Position");
    Check(BlockbenchWorkflow.FindNameField(editor)?.Value == "cube",
        "v29 name field found by label");

    // Splash screen: recent-project rows are NOT cubes.
    var splash = new List<BbElement> {
        new("Generic Model", "ListItem", X: 200, Y: 500, Width: 300, Height: 90),
        new("my_project", "ListItem", X: 200, Y: 200, Width: 300, Height: 40),
        new("Recent", "Text", X: 200, Y: 160, Width: 80, Height: 16),
    };
    Check(!BlockbenchWorkflow.EditorOpen(splash) &&
        BlockbenchWorkflow.FindOutlinerElement(splash, "rocket", 1366)
            is null,
        "v29 splash rows never treated as cube");

    // Already renamed row wins; inline input is the focused Edit.
    var renamed = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("cube", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22),
        new("rocket", "TreeItem", X: 20, Y: 570, Width: 180, Height: 22),
        new("", "Edit", "rocket", Focused: true,
            X: 36, Y: 570, Width: 120, Height: 20),
    };
    Check(BlockbenchWorkflow.FindOutlinerElement(renamed, "rocket", 1366)
            ?.Name == "rocket" &&
        BlockbenchWorkflow.FindInlineRenameInput(renamed)?.Value
            == "rocket",
        "v29 renamed row + inline input found");

    // Group/Text fallback only left-panel cube-named; right-panel
    // lookalike and generic labels are not candidates.
    var electron = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("cube", "Group", X: 30, Y: 545, Width: 170, Height: 22),
        new("cube", "Group", X: 1100, Y: 545, Width: 170, Height: 22),
        new("Properties", "Group", X: 30, Y: 600, Width: 170, Height: 22),
    };
    Check(BlockbenchWorkflow.FindOutlinerElement(electron, "rocket", 1366)
            ?.X == 30,
        "v29 left-panel group fallback, right panel ignored");

    // Effective sizes: explicit, uniform single, direction.
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    Check(bb.ResizeDirection == 1,
        "v29 وكبره parses bigger direction");
    Check(BlockbenchWorkflow.EffectiveTargetSize(
            bb, new[] { 8.0, 8, 8 }, 3)
            .SequenceEqual(new[] { 16.0, 16, 16 }),
        "v29 bigger doubles baseline");
    var bbSmall = new BlockbenchTaskState(
        "in Blockbench make the cube smaller");
    Check(bbSmall.ResizeDirection == -1 &&
        BlockbenchWorkflow.EffectiveTargetSize(
            bbSmall, new[] { 8.0, 8, 8 }, 3)
            .SequenceEqual(new[] { 4.0, 4, 4 }),
        "v29 smaller halves baseline");
    var bbSize = new BlockbenchTaskState(
        "in Blockbench rename the cube to rocket and resize it to 16x16x16");
    Check(BlockbenchWorkflow.EffectiveTargetSize(
            bbSize, new[] { 8.0, 8, 8 }, 3)
            .SequenceEqual(new[] { 16.0, 16, 16 }),
        "v29 explicit size written as-is");
    var bbUniform = new BlockbenchTaskState(
        "in Blockbench resize the cube size 32");
    Check(BlockbenchWorkflow.EffectiveTargetSize(
            bbUniform, new[] { 8.0, 8, 8 }, 3)
            .SequenceEqual(new[] { 32.0, 32, 32 }),
        "v29 single size is uniform cube");
    Check(BlockbenchWorkflow.EffectiveTargetSize(
            bb, null, 3).Count == 0 &&
        BlockbenchWorkflow.CandidatesNote(editor).Contains("TreeItem:cube"),
        "v29 no baseline no invented size; candidates logged");
}

// ---- v30: Mesh menu, rocketrocket append, size panel geometry ----
{
    // Log geometry: "Mesh" menu Group @352,14 (top bar) vs the
    // outliner row in the bottom panel. Menu must never win.
    var els = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("Mesh", "Group", X: 326, Y: 4, Width: 53, Height: 20),
        new("Mesh", "TreeItem", X: 326, Y: 4, Width: 53, Height: 20),
        new("group", "Group", X: 20, Y: 545, Width: 180, Height: 22),
        new("visibility mesh", "Group",
            X: 20, Y: 570, Width: 180, Height: 22),
    };
    var row = BlockbenchWorkflow.FindOutlinerElement(els, "rocket", 1366);
    Check(row is not null && row.Y > 500 &&
        row.Name.Contains("mesh"),
        "v30 outliner row y>500 wins, Mesh menu y<40 excluded");
    Check(BlockbenchWorkflow.OutlinerCandidates(els, "rocket", 1366)
            .All(e => e.Y >= 40),
        "v30 no top-menu candidate at all");
    // Repair row: previous append left rocketrocket in the outliner.
    var repair = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("Mesh", "Group", X: 326, Y: 4, Width: 53, Height: 20),
        new("group", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22),
        new("rocketrocket", "TreeItem",
            X: 20, Y: 570, Width: 180, Height: 22),
    };
    Check(BlockbenchWorkflow.FindOutlinerElement(repair, "rocket", 1366)
            ?.Name == "rocketrocket",
        "v30 rocketrocket repair row preferred for re-rename");

    // Exact token, not contains.
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    Check(!bb.NameVerified(new List<BbElement> {
            new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
            new("rocketrocket", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22) }, 1366, 768) &&
        bb.NameVerified(new List<BbElement> {
            new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
            new("visibility rocket", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22) }, 1366, 768) &&
        bb.NameVerified(new List<BbElement> {
            new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
            new("rocket", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22) }, 1366, 768) &&
        !bb.NameVerified(new List<BbElement> {
            new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
            new("cube", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22),
            new("Name", "Edit", "rocketrocket", X: 1120, Y: 700, Width: 120, Height: 22) }, 1366, 768) &&
        !bb.NameVerified(new List<BbElement> {
            new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
            new("cube", "TreeItem", X: 20, Y: 545, Width: 180, Height: 22),
            new("Name", "Edit", "rocket", X: 1120, Y: 700, Width: 120, Height: 22) }, 1366, 768),
        "v30 name verified exact token, rocketrocket and bare Name field never");
    Check(BlockbenchWorkflow.HasExactToken("visibility rocket", "rocket") &&
        !BlockbenchWorkflow.HasExactToken("rocketrocket", "rocket") &&
        BlockbenchWorkflow.HasExactToken("\ue001rocket\ue002", "rocket"),
        "v30 HasExactToken boundaries");
    // Typing the appended form is blocked even with label=name;
    // the exact name into the name field stays allowed.
    Check(bb.Validate(new DesktopAction("type",
            Text: "rocketrocket", Label: "name"), els) is not null &&
        bb.Validate(new DesktopAction("type",
            Text: "rocket", Label: "name"), els) is null,
        "v30 type guard exact name only (ctrl+a replace)");

    // Size row in the bottom properties panel, Size label NOT
    // before the edits in document order, Position row below.
    var panel = new List<BbElement> {
        new("", "Edit", "16", X: 242, Y: 633, Width: 40, Height: 20),
        new("", "Edit", "8", X: 290, Y: 633, Width: 40, Height: 20),
        new("", "Edit", "8", X: 338, Y: 633, Width: 40, Height: 20),
        new("Size", "Text", X: 180, Y: 633, Width: 40, Height: 16),
        new("Position", "Text", X: 180, Y: 670, Width: 60, Height: 16),
        new("", "Edit", "0", X: 242, Y: 670, Width: 40, Height: 20),
        new("", "Edit", "0", X: 290, Y: 670, Width: 40, Height: 20),
        new("", "Edit", "0", X: 338, Y: 670, Width: 40, Height: 20),
        new("", "Edit", "1", X: 1200, Y: 100, Width: 40, Height: 20),
    };
    var fields = BlockbenchWorkflow.FindSizeFields(panel, 1366);
    Check(fields.Count == 3 &&
        fields.Select(f => f.Value).SequenceEqual(
            new[] { "16", "8", "8" }) &&
        fields[0].X == 242,
        "v30 size row bottom panel geometry 16,8,8 not Position");
    Check(BlockbenchTaskState.SizeFieldValues(panel)
            .SequenceEqual(new[] { 16.0, 8, 8 }),
        "v30 SizeFieldValues reads same geometry row");
    Check(BlockbenchWorkflow.NumericEditCandidatesNote(panel)
            .Contains("Edit:=16@242,633") &&
        BlockbenchWorkflow.NumericEdits(panel).Count == 7,
        "v30 all numeric edits logged with values+coords");
    // Right-panel row (y<500) still found by geometry.
    var right = new List<BbElement> {
        new("Size", "Text", X: 1100, Y: 160, Width: 40, Height: 16),
        new("", "Edit", "16", X: 1150, Y: 158, Width: 36, Height: 20),
        new("", "Edit", "16", X: 1190, Y: 158, Width: 36, Height: 20),
        new("", "Edit", "16", X: 1230, Y: 158, Width: 36, Height: 20),
    };
    Check(BlockbenchWorkflow.FindSizeFields(right, 1366).Count == 3,
        "v30 size row right panel geometry");
}


// ---- v31: properties panel closed, Tools wander, offscreen ids ----
{
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    // Log state: rename done, properties panel closed
    // (numeric_edits=[]), Tools chevron + offscreen place_cube
    // in the snapshot, Element tab available to open in code.
    var closed = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("visibility rocket", "TreeItem",
            X: 20, Y: 570, Width: 180, Height: 22),
        new("Tools (102/147)", "Group",
            X: 1100, Y: 520, Width: 200, Height: 24),
        new("chevron_right Tools", "Button",
            X: 1300, Y: 520, Width: 24, Height: 24),
        new("Sessions", "Group", X: 1100, Y: 550, Width: 200, Height: 24),
        new("Resources", "Group", X: 1100, Y: 580, Width: 200, Height: 24),
        new("place_cube", "Button", Id: 77,
            X: 600, Y: 1931, Width: 24, Height: 24),
        new("Element", "TabItem", X: 1050, Y: 640, Width: 90, Height: 24),
        new("Properties", "Group", X: 1050, Y: 670, Width: 120, Height: 24),
    };
    Check(!BlockbenchWorkflow.PropertiesPanelOpen(closed, 1366, 768) &&
        BlockbenchWorkflow.NumericEdits(closed).Count == 0,
        "v31 closed properties panel: no size row, no numeric edits");
    var targets = BlockbenchWorkflow.PropertiesPanelTargets(
        closed, 1366, 768);
    Check(targets.Count >= 2 && targets[0].Name == "Element" &&
        targets.All(t => !BlockbenchWorkflow
            .IsForbiddenPanelName(t.Name)) &&
        targets.All(t => BlockbenchWorkflow
            .IsOnScreen(t, 1366, 768)),
        "v31 Element tab is first properties target, panels excluded");
    Check(BlockbenchWorkflow.PropertiesScrollTarget(
            closed, 1366, 768)?.Name == "Element",
        "v31 scroll target is the Element panel, never Tools");

    // Model clicks: Tools/Sessions/Resources by label or element,
    // offscreen element_id, offscreen raw coords — all refused.
    Check(bb.Validate(new DesktopAction("click",
            Label: "Tools (102/147)"), closed, 1366, 768)
            is { } toolsMsg && toolsMsg.Contains("blockbench_panel") &&
        bb.Validate(new DesktopAction("click", Label: "Sessions"),
            closed, 1366, 768) is not null &&
        bb.Validate(new DesktopAction("click", Label: "Resources"),
            closed, 1366, 768) is not null &&
        bb.Validate(new DesktopAction("click",
            Label: "chevron_right Tools"), closed, 1366, 768)
            is not null,
        "v31 Tools/Sessions/Resources clicks forbidden");
    Check(bb.Validate(new DesktopAction("click", ElementId: 77),
            closed, 1366, 768) is { } offMsg &&
        offMsg.Contains("blockbench_offscreen") &&
        offMsg.Contains("1943"),
        "v31 offscreen place_cube element_id refused, not clamped");
    Check(bb.Validate(new DesktopAction("click",
            Label: "place_cube"), closed, 1366, 768) is not null &&
        bb.Validate(new DesktopAction("click", X: 500, Y: 1943),
            closed, 1366, 768) is not null &&
        bb.Validate(new DesktopAction("click", X: 500, Y: 500,
            Label: "rocket"), closed, 1366, 768) is null &&
        bb.Validate(new DesktopAction("click", Label: "Element"),
            closed, 1366, 768) is null,
        "v31 offscreen label/coords refused, on-screen allowed");
    Check(!BlockbenchWorkflow.IsOnScreen(
            closed.First(e => e.Name == "place_cube"), 1366, 768) &&
        BlockbenchWorkflow.IsForbiddenPanelName("Tools (102/147)") &&
        !BlockbenchWorkflow.IsForbiddenPanelName("Element") &&
        !BlockbenchWorkflow.IsForbiddenPanelName("rocket"),
        "v31 on-screen + forbidden-panel primitives");

    // After code opens the panel + scrolls, the Size row appears
    // on-screen; an identical offscreen row must not be chosen
    // or verify the resize.
    var open = new List<BbElement>(closed) {
        new("Size", "Text", X: 1050, Y: 700, Width: 40, Height: 16),
        new("", "Edit", "16", X: 1100, Y: 698, Width: 36, Height: 20),
        new("", "Edit", "16", X: 1140, Y: 698, Width: 36, Height: 20),
        new("", "Edit", "16", X: 1180, Y: 698, Width: 36, Height: 20),
        new("", "Edit", "99", X: 1100, Y: 1931, Width: 36, Height: 20),
        new("", "Edit", "99", X: 1140, Y: 1931, Width: 36, Height: 20),
        new("", "Edit", "99", X: 1180, Y: 1931, Width: 36, Height: 20),
    };
    var fields = BlockbenchWorkflow.FindSizeFields(open, 1366, 768);
    Check(BlockbenchWorkflow.PropertiesPanelOpen(open, 1366, 768) &&
        fields.Count == 3 &&
        fields.All(f => f.Value == "16") &&
        fields.All(f => BlockbenchWorkflow
            .IsOnScreen(f, 1366, 768)),
        "v31 opened panel size row on-screen, offscreen row ignored");
}

// ---- v32: offscreen armature row, expand_more, File Name ----
{
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    // Log geometry: offscreen list_armature_bones @1202,1007,
    // generic expand_more @1351,124, numeric_edits=[], and the
    // real rocket/cube outliner row at y 500-700, x<900.
    var els = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("list_armature_bones", "ListItem",
            X: 1150, Y: 995, Width: 104, Height: 24),
        new("armature bones", "ListItem",
            X: 1100, Y: 600, Width: 180, Height: 22),
        new("Tools", "ListItem", X: 1100, Y: 560, Width: 180, Height: 22),
        new("visibility cube", "ListItem",
            X: 20, Y: 600, Width: 180, Height: 22),
        new("visibility rocket", "ListItem",
            X: 20, Y: 640, Width: 180, Height: 22),
        new("expand_more", "Button",
            X: 1339, Y: 112, Width: 24, Height: 24),
        new("chevron_right", "Button",
            X: 1300, Y: 600, Width: 24, Height: 24),
    };
    var row = BlockbenchWorkflow.FindOutlinerElement(
        els, "rocket", 1366, 768);
    Check(row is not null && row.Name.Contains("rocket") &&
        row.CenterY is >= 500 and <= 700 && row.CenterX < 900,
        "v32 rocket row y500-700 x<900 wins over armature/tools");
    var cands = BlockbenchWorkflow.OutlinerCandidates(
        els, "rocket", 1366, 768);
    Check(cands.Count > 0 && cands.All(e =>
            BlockbenchWorkflow.IsOnScreen(e, 1366, 768)) &&
        cands.All(e => !e.Name.Contains("armature")) &&
        cands.All(e => !BlockbenchWorkflow
            .IsForbiddenPanelName(e.Name)),
        "v32 outliner candidates on-screen only, no armature/tools");
    // No labelled Element/Properties: generic chevrons are NOT
    // properties targets (host takes the keyboard route instead).
    Check(BlockbenchWorkflow.PropertiesPanelTargets(
            els, 1366, 768).Count == 0,
        "v32 expand_more/chevron never a properties target");
    var labelled = new List<BbElement>(els) {
        new("Element", "TabItem", X: 1050, Y: 640, Width: 90, Height: 24),
    };
    var labelledTargets = BlockbenchWorkflow
        .PropertiesPanelTargets(labelled, 1366, 768);
    Check(labelledTargets.Count == 1 &&
        labelledTargets[0].Name == "Element",
        "v32 only labelled Element/Properties target");
    // Right-panel log: on-screen right Edit/Text only.
    var panel = new List<BbElement> {
        new("UV", "Text", X: 1100, Y: 200, Width: 40, Height: 16),
        new("", "Edit", "8", X: 1150, Y: 240, Width: 36, Height: 20),
        new("Size", "Text", X: 1100, Y: 1007, Width: 40, Height: 16),
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
    };
    var note = BlockbenchWorkflow.RightPanelCandidatesNote(
        panel, 1366, 768);
    Check(note.Contains("Text:UV@1100,200") &&
        note.Contains("Edit:=8@1150,240") &&
        !note.Contains("1007") && !note.Contains("Outliner"),
        "v32 right-panel candidates on-screen right Edit/Text");

    // File Name (new-project dialog) is not the cube Name field:
    // no verification, no workflow field, no model typing route.
    var dialog = new List<BbElement> {
        new("Generic Model", "ListItem",
            X: 200, Y: 500, Width: 300, Height: 90),
        new("File Name", "Edit", "rocket", Focused: true,
            X: 500, Y: 300, Width: 200, Height: 24),
        new("Format", "Text", X: 500, Y: 340, Width: 60, Height: 16),
        new("Create New Model", "Button",
            X: 600, Y: 400, Width: 160, Height: 32),
        new("rocket", "Text", X: 500, Y: 260, Width: 80, Height: 16),
    };
    Check(BlockbenchWorkflow.IsNewProjectDialog(dialog) &&
        !bb.NameVerified(dialog) &&
        BlockbenchWorkflow.FindNameField(dialog) is null &&
        BlockbenchWorkflow.FindInlineRenameInput(dialog) is null,
        "v32 File Name field never verifies/fills cube rename");
    Check(!bb.NameVerified(new List<BbElement> {
            new("File Name", "Edit", "rocket") }) &&
        bb.Validate(new DesktopAction("type",
            Text: "rocket", Label: "file name"), dialog)
            is not null &&
        bb.Validate(new DesktopAction("type",
            Text: "rocket", Label: "name"), dialog) is null,
        "v32 typing rocket into File Name blocked, Name allowed");
    var both = new List<BbElement> {
        new("File Name", "Edit", "project",
            X: 500, Y: 300, Width: 200, Height: 24),
        new("Name", "Edit", "cube",
            X: 1100, Y: 300, Width: 120, Height: 20),
    };
    Check(BlockbenchWorkflow.FindNameField(both)?.Value == "cube",
        "v32 real Name field preferred over File Name");
}

// ---- v33: Paint palette closed, Blockbench Paint mode tab ----
{
    // Colour label -> canonical, any language; toolbar words
    // are not colours.
    Check(DrawTaskState.CanonicalColorForLabel("أحمر") == "red" &&
        DrawTaskState.CanonicalColorForLabel("اللون الأحمر") == "red" &&
        DrawTaskState.CanonicalColorForLabel("Red") == "red" &&
        DrawTaskState.CanonicalColorForLabel("أزرق") == "blue" &&
        DrawTaskState.CanonicalColorForLabel("Brushes") is null &&
        DrawTaskState.CanonicalColorForLabel("فرش") is null,
        "v33 colour label canonical ar/en, Brushes not a colour");

    // Palette CLOSED in Paint 3D (log): no swatch exposed, only
    // the Brushes toolbar. Exact colour lookup misses honestly
    // and the opener is Brushes — code clicks it, re-reads,
    // retries (host), instead of OCR-hunting «أحمر».
    var closed = new List<BbElement> {
        new("Brushes", "Button", X: 100, Y: 60, Width: 80, Height: 60),
        new("2D shapes", "Button", X: 200, Y: 60, Width: 80, Height: 60),
        new("Canvas", "Document", X: 0, Y: 140, Width: 900, Height: 500),
    };
    Check(DrawTaskState.FindColorElement(closed, "red", 1366, 768)
            is null &&
        DrawTaskState.FindPaletteOpener(closed, 1366, 768)?.Name
            == "Brushes",
        "v33 palette closed: no swatch, Brushes opener");
    // Arabic toolbar: الفرش ranks before الألوان (the Brushes
    // panel holds the swatches); الألوان alone still opens.
    var closedAr = new List<BbElement> {
        new("الألوان", "Button", X: 100, Y: 60, Width: 80, Height: 60),
        new("الفرش", "Button", X: 200, Y: 60, Width: 80, Height: 60),
    };
    Check(DrawTaskState.FindPaletteOpener(closedAr, 1366, 768)?.Name
            == "الفرش" &&
        DrawTaskState.FindPaletteOpener(
            closedAr.Take(1).ToList(), 1366, 768)?.Name == "الألوان",
        "v33 palette opener الفرش before الألوان, الألوان alone ok");

    // Palette OPEN: swatch named "Red" in UIA, label «أحمر» —
    // exact alias match clicks it, no OCR. The large current-
    // colour preview with the same name loses to the swatch.
    var open = new List<BbElement> {
        new("Brushes", "Button", X: 100, Y: 60, Width: 80, Height: 60),
        new("Red", "Text", X: 1100, Y: 200, Width: 200, Height: 80),
        new("Red", "Button", X: 1150, Y: 320, Width: 36, Height: 36),
        new("Blue", "Button", X: 1200, Y: 320, Width: 36, Height: 36),
        new("Reddish brown", "Button",
            X: 1250, Y: 320, Width: 36, Height: 36),
    };
    var swatch = DrawTaskState.FindColorElement(open,
        DrawTaskState.CanonicalColorForLabel("أحمر")!, 1366, 768);
    Check(swatch is not null && swatch.Role == "Button" &&
        swatch.Width == 36 && swatch.X == 1150,
        "v33 أحمر label exact-matches Red swatch, not preview");
    // Arabic-named swatch also exact; disabled/offscreen never.
    var arabicSwatch = new List<BbElement> {
        new("أحمر", "Button", X: 1150, Y: 320, Width: 36, Height: 36),
        new("Red", "Button", Enabled: false,
            X: 1200, Y: 320, Width: 36, Height: 36),
        new("Blue", "Button", X: 1150, Y: 1007, Width: 36, Height: 36),
    };
    Check(DrawTaskState.FindColorElement(arabicSwatch, "red",
            1366, 768)?.Name == "أحمر" &&
        DrawTaskState.FindColorElement(arabicSwatch, "blue",
            1366, 768) is null,
        "v33 arabic swatch exact, offscreen blue ignored");

    // Blockbench mode tabs: deployed_code Edit / format_paint
    // Paint / movie Animate, sitting in the outliner preferred
    // zone as ListItems (log geometry). Edit tab is found for
    // the workflow's first click; Paint/Animate are never
    // outliner candidates and never model-clickable; a cube
    // named paint ("visibility paint") is still a row.
    var bbEls = new List<BbElement> {
        new("Edit", "MenuItem", Id: 1, X: 60, Y: 8, Width: 40, Height: 20),
        new("deployed_code Edit", "ListItem", Id: 2,
            X: 500, Y: 48, Width: 90, Height: 28),
        new("format_paint Paint", "ListItem", Id: 3,
            X: 100, Y: 620, Width: 160, Height: 24),
        new("movie Animate", "ListItem", Id: 4,
            X: 100, Y: 560, Width: 160, Height: 24),
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("visibility rocket", "ListItem", Id: 5,
            X: 20, Y: 640, Width: 180, Height: 22),
        new("visibility paint", "ListItem", Id: 6,
            X: 20, Y: 670, Width: 180, Height: 22),
    };
    Check(BlockbenchWorkflow.FindEditModeTab(bbEls, 1366, 768)
            ?.Name == "deployed_code Edit",
        "v33 Edit mode tab deployed_code, not Edit menu");
    Check(BlockbenchWorkflow.IsModeTab(bbEls[2]) &&
        BlockbenchWorkflow.ModeOf(bbEls[2]) == "paint" &&
        BlockbenchWorkflow.IsModeTab(bbEls[3]) &&
        BlockbenchWorkflow.ModeOf(bbEls[3]) == "animate" &&
        !BlockbenchWorkflow.IsModeTab(bbEls[6]),
        "v33 Paint/Animate mode tabs, cube named paint is a row");
    var bbCands = BlockbenchWorkflow.OutlinerCandidates(
        bbEls, "rocket", 1366, 768);
    Check(bbCands.Count > 0 &&
        bbCands.All(e => !BlockbenchWorkflow.IsModeTab(e)) &&
        BlockbenchWorkflow.FindOutlinerElement(bbEls, "rocket",
            1366, 768)?.Name == "visibility rocket",
        "v33 outliner candidates exclude Paint/Animate/Edit tabs");
    Check(BlockbenchWorkflow.ForbiddenModelClick(
            new DesktopAction("click", Label: "format_paint Paint",
                ElementId: 3), bbEls, 1366, 768)
            ?.Contains("blockbench_mode") == true &&
        BlockbenchWorkflow.ForbiddenModelClick(
            new DesktopAction("click", Label: "Paint"),
            bbEls, 1366, 768)
            ?.Contains("blockbench_mode") == true &&
        BlockbenchWorkflow.ForbiddenModelClick(
            new DesktopAction("click", Label: "deployed_code Edit",
                ElementId: 2), bbEls, 1366, 768) is null,
        "v33 model Paint tab blocked, Edit tab allowed");
}

// ---- v34: outliner Y>=400 only, Y<120 chrome, glyph Paint tab ----
{
    // Log geometry: glyph Paint tab ListItem @1181,69 (centre
    // 1220,84) was selected as the cube — glyph token defeated
    // IsModeTabName and y=69 escaped the y<40 menu cutoff, and
    // ranking never forbade top chrome when it was the only
    // candidate. Hard gate now: candidates Y>=400 only, no
    // element Y<120, glyph mode tabs recognized anywhere.
    var els = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("\uF1FC Paint", "ListItem", Id: 1,
            X: 1181, Y: 69, Width: 78, Height: 30),
        // Glyph tab even inside the outliner zone: still chrome.
        new("\uF1FC Paint", "ListItem", Id: 2,
            X: 100, Y: 620, Width: 160, Height: 24),
        new("\uF008 Animate", "ListItem", Id: 3,
            X: 100, Y: 560, Width: 160, Height: 24),
        // Just above the floor: a real-looking row at Y=399 and
        // top-band rows are never candidates.
        new("visibility cube", "ListItem", Id: 4,
            X: 20, Y: 399, Width: 180, Height: 22),
        new("visibility cube", "ListItem", Id: 5,
            X: 20, Y: 119, Width: 180, Height: 22),
        // Bounds-less exact-name row: unverifiable geometry.
        new("rocket", "TreeItem", Id: 6),
        // Boundary Y=400 is included; cube named paint survives.
        new("visibility rocket", "ListItem", Id: 7,
            X: 20, Y: 400, Width: 180, Height: 22),
        new("visibility paint", "ListItem", Id: 8,
            X: 20, Y: 670, Width: 180, Height: 22),
        // Glyph-only icon row inside the zone: chrome, no name.
        new("\uF1FC", "ListItem", Id: 9,
            X: 20, Y: 640, Width: 180, Height: 22),
    };
    Check(BlockbenchWorkflow.IsModeTab(els[1]) &&
        BlockbenchWorkflow.ModeOf(els[1]) == "paint" &&
        BlockbenchWorkflow.IsModeTab(els[2]) &&
        BlockbenchWorkflow.IsModeTab(els[3]) &&
        BlockbenchWorkflow.ModeOf(els[3]) == "animate" &&
        !BlockbenchWorkflow.IsModeTab(els[8]),
        "v34 glyph Paint/Animate tabs recognized, paint cube row");
    Check(BlockbenchWorkflow.IsTopChrome(els[1]) &&
        BlockbenchWorkflow.IsTopChrome(els[5]) &&
        !BlockbenchWorkflow.IsOutlinerZone(els[4]) &&
        BlockbenchWorkflow.IsOutlinerZone(els[7]),
        "v34 Y<120 top chrome, Y=399 out, Y=400 in");
    var cands = BlockbenchWorkflow.OutlinerCandidates(
        els, "rocket", 1366, 768);
    Check(cands.Count == 2 &&
        cands.All(e => e.Y >= 400) &&
        cands.All(e => e.Y >= 120) &&
        cands.All(e => e.Id is 7 or 8) &&
        BlockbenchWorkflow.FindOutlinerElement(els, "rocket",
            1366, 768)?.Id == 7,
        "v34 candidates Y>=400 only, glyph tabs/top rows excluded");
    // No honest candidate -> null, never the Paint tab.
    var onlyChrome = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("\uF1FC Paint", "ListItem", Id: 1,
            X: 1181, Y: 69, Width: 78, Height: 30),
        new("visibility cube", "ListItem", Id: 2,
            X: 20, Y: 300, Width: 180, Height: 22),
    };
    Check(BlockbenchWorkflow.OutlinerCandidates(
            onlyChrome, "rocket", 1366, 768).Count == 0 &&
        BlockbenchWorkflow.FindOutlinerElement(
            onlyChrome, "rocket", 1366, 768) is null,
        "v34 only top chrome -> no candidate, not Paint tab");
    // Model clicks on the glyph tab blocked by label and by id;
    // glyph Edit tab is found for code and stays model-allowed
    // despite sitting in the Y<120 band.
    var tabs = new List<BbElement> {
        new("Edit", "MenuItem", Id: 1, X: 60, Y: 8, Width: 40, Height: 20),
        new("\uF121 Edit", "ListItem", Id: 2,
            X: 1040, Y: 69, Width: 78, Height: 30),
        new("\uF1FC Paint", "ListItem", Id: 3,
            X: 1181, Y: 69, Width: 78, Height: 30),
    };
    Check(BlockbenchWorkflow.FindEditModeTab(tabs, 1366, 768)
            ?.Id == 2 &&
        BlockbenchWorkflow.ForbiddenModelClick(
            new DesktopAction("click", Label: "\uF1FC Paint",
                ElementId: 3), tabs, 1366, 768)
            ?.Contains("blockbench_mode") == true &&
        BlockbenchWorkflow.ForbiddenModelClick(
            new DesktopAction("click", ElementId: 3),
            tabs, 1366, 768)
            ?.Contains("blockbench_mode") == true &&
        BlockbenchWorkflow.ForbiddenModelClick(
            new DesktopAction("click", Label: "\uF121 Edit",
                ElementId: 2), tabs, 1366, 768) is null,
        "v34 glyph Paint blocked, glyph Edit tab found+allowed");
    // Group/Text fallback obeys the same floor.
    var fallback = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("cube", "Group", Id: 1, X: 20, Y: 119, Width: 180, Height: 22),
        new("cube", "Group", Id: 2, X: 20, Y: 399, Width: 180, Height: 22),
        new("visibility rocket", "Group", Id: 3,
            X: 20, Y: 450, Width: 180, Height: 22),
    };
    var fbCands = BlockbenchWorkflow.OutlinerCandidates(
        fallback, "rocket", 1366, 768);
    Check(fbCands.Count == 1 && fbCands[0].Id == 3 &&
        fbCands.All(e => e.Y >= 400),
        "v34 Group fallback Y>=400 only, Y<120 excluded");
}


// ---- v35: deterministic Add Cube, skip properties w/o cube ----
{
    // Editor open, empty outliner: add_2/Add Cube exact only.
    var empty = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("add_2", "Text", Id: 1, X: 240, Y: 520, Width: 24, Height: 24),
        new("Add Mesh", "Button", Id: 2, X: 270, Y: 520, Width: 80, Height: 24),
        new("Add Group", "Button", Id: 3, X: 360, Y: 520, Width: 80, Height: 24),
        new("place_cube Place Cube", "Button", Id: 4,
            X: 240, Y: 1931, Width: 120, Height: 24),
    };
    Check(BlockbenchWorkflow.EditorOpen(empty) &&
        !BlockbenchWorkflow.HasOutlinerCube(empty, "rocket", 1366, 768) &&
        BlockbenchWorkflow.ShouldAddCube(empty, "rocket", 1366, 768),
        "v35 editor + no outliner cube -> add cube in code");
    Check(BlockbenchWorkflow.FindAddCubeButton(empty, 1366, 768)
            ?.Name == "add_2",
        "v35 exact add_2 wins, Add Mesh/Group/place_cube ignored");
    var labelled = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("Add Cube", "Button", Id: 1, X: 240, Y: 520, Width: 90, Height: 24),
        new("add_2", "Button", Enabled: false, Id: 2,
            X: 340, Y: 520, Width: 24, Height: 24),
        new("Add Cube", "Button", Id: 3, X: 240, Y: 1007, Width: 90, Height: 24),
    };
    Check(BlockbenchWorkflow.FindAddCubeButton(labelled, 1366, 768)
            ?.Id == 1,
        "v35 exact Add Cube on-screen, disabled/offscreen ignored");
    // Confirm dialog: exact Button only, never OCR-ish text.
    var dialog = new List<BbElement> {
        new("Confirm", "Text", Id: 1, X: 600, Y: 400, Width: 80, Height: 24),
        new("Confirm", "Button", Id: 2, X: 700, Y: 400, Width: 80, Height: 24),
        new("Cancel", "Button", Id: 3, X: 800, Y: 400, Width: 80, Height: 24),
        new("Confirm", "Button", Id: 4, X: 700, Y: 1007, Width: 80, Height: 24),
    };
    Check(BlockbenchWorkflow.FindConfirmButton(dialog, 1366, 768)
            ?.Id == 2 &&
        BlockbenchWorkflow.FindConfirmButton(empty, 1366, 768) is null,
        "v35 exact Confirm button, offscreen ignored, absent=null");
    // Cube present -> never add another; splash/dialog -> no add.
    var withCube = new List<BbElement>(empty) {
        new("visibility cube", "ListItem", Id: 9,
            X: 20, Y: 600, Width: 180, Height: 22),
    };
    Check(BlockbenchWorkflow.HasOutlinerCube(withCube, "rocket",
            1366, 768) &&
        !BlockbenchWorkflow.ShouldAddCube(withCube, "rocket",
            1366, 768),
        "v35 cube row present -> no deterministic add");
    var splash = new List<BbElement> {
        new("Generic Model", "ListItem", X: 200, Y: 500, Width: 300, Height: 90),
    };
    var newProject = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("File Name", "Edit", "rocket", X: 500, Y: 300, Width: 200, Height: 24),
        new("Format", "Text", X: 500, Y: 340, Width: 60, Height: 16),
        new("add_2", "Text", X: 240, Y: 520, Width: 24, Height: 24),
    };
    Check(!BlockbenchWorkflow.ShouldAddCube(splash, "rocket",
            1366, 768) &&
        !BlockbenchWorkflow.ShouldAddCube(newProject, "rocket",
            1366, 768),
        "v35 splash/new-project dialog -> no add cube");
}


// ---- v36: add_cube decision never silent ----
{
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    // Project title/tab carrying rocket is NOT rename evidence
    // and must not suppress Add Cube (v35 silent gate).
    var titled = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("add_2", "Text", Id: 1, X: 240, Y: 520, Width: 24, Height: 24),
        new("● rocket - Blockbench", "Text", X: 700, Y: 4, Width: 160, Height: 16),
        new("rocket", "ListItem", X: 700, Y: 34, Width: 120, Height: 24),
    };
    Check(!bb.NameVerified(titled, 1366, 768),
        "v36 title/tab rocket does not verify rename");
    var d1 = BlockbenchWorkflow.DecideAddCube(titled, "rocket",
        1366, 768, nameVerified: bb.NameVerified(titled, 1366, 768));
    Check(d1.ShouldAdd && d1.Reason == "add_cube" &&
        d1.Editor && !d1.HasCube && d1.Button?.Name == "add_2",
        "v36 decision add_cube despite rocket title");
    // Hidden (offscreen) new-project dialog does not block.
    var hiddenDialog = new List<BbElement>(titled) {
        new("File Name", "Edit", "rocket", X: 500, Y: 1007, Width: 200, Height: 24),
        new("Format", "Text", X: 500, Y: 1050, Width: 60, Height: 16),
    };
    var d2 = BlockbenchWorkflow.DecideAddCube(hiddenDialog,
        "rocket", 1366, 768);
    Check(d2.ShouldAdd && !d2.NewProjectDialog,
        "v36 hidden dialog does not suppress add cube");
    // Visible dialog blocks, with reason.
    var visibleDialog = new List<BbElement>(titled) {
        new("File Name", "Edit", "rocket", X: 500, Y: 300, Width: 200, Height: 24),
        new("Format", "Text", X: 500, Y: 340, Width: 60, Height: 16),
    };
    var d3 = BlockbenchWorkflow.DecideAddCube(visibleDialog,
        "rocket", 1366, 768);
    Check(!d3.ShouldAdd && d3.Reason == "new_project_dialog",
        "v36 visible dialog blocks with reason");
    // Missing button: should_add true, reason logged, retryable
    // (host marks attempted only on an actual click).
    var noButton = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
    };
    var d4 = BlockbenchWorkflow.DecideAddCube(noButton, "rocket",
        1366, 768);
    Check(d4.ShouldAdd && d4.Reason == "add_button_missing" &&
        d4.Button is null,
        "v36 missing add button decision reason");
    // Cube present / already attempted reasons.
    var withCube = new List<BbElement>(titled) {
        new("visibility cube", "ListItem", X: 20, Y: 600, Width: 180, Height: 22),
    };
    Check(BlockbenchWorkflow.DecideAddCube(withCube, "rocket",
            1366, 768).Reason == "cube_present" &&
        BlockbenchWorkflow.DecideAddCube(titled, "rocket",
            1366, 768, alreadyAttempted: true).Reason ==
            "already_attempted",
        "v36 cube_present / already_attempted reasons");
    // Real outliner row still verifies.
    Check(bb.NameVerified(withCube.Concat(new[] {
            new BbElement("visibility rocket", "ListItem",
                X: 20, Y: 640, Width: 180, Height: 22) }).ToList(),
        1366, 768),
        "v36 outliner rocket row verifies rename");
}


// ---- v37: deterministic new-project Confirm, then add_cube ----
{
    // Visible new-project dialog + exact Confirm Button.
    var dialog = new List<BbElement> {
        new("File Name", "Edit", "", X: 500, Y: 300, Width: 200, Height: 24),
        new("Format", "Text", X: 500, Y: 340, Width: 60, Height: 16),
        new("Confirm", "Text", Id: 1, X: 600, Y: 400, Width: 80, Height: 24),
        new("Confirm", "Button", Id: 2, X: 700, Y: 400, Width: 80, Height: 24),
        new("Cancel", "Button", Id: 3, X: 800, Y: 400, Width: 80, Height: 24),
    };
    var c1 = BlockbenchWorkflow.DecideNewProjectConfirm(
        dialog, 1366, 768);
    Check(c1.ShouldConfirm && c1.Reason == "confirm_new_project" &&
        c1.Dialog && c1.Button?.Id == 2,
        "v37 visible dialog -> confirm exact Button in code");
    // No dialog: a stray Confirm is never clicked here.
    var editor = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("add_2", "Text", Id: 1, X: 240, Y: 520, Width: 24, Height: 24),
        new("Confirm", "Button", Id: 2, X: 700, Y: 400, Width: 80, Height: 24),
    };
    var c2 = BlockbenchWorkflow.DecideNewProjectConfirm(
        editor, 1366, 768);
    Check(!c2.ShouldConfirm && c2.Reason == "no_dialog" &&
        c2.Button is null &&
        BlockbenchWorkflow.DecideAddCube(editor, "rocket",
            1366, 768).ShouldAdd,
        "v37 no dialog -> no confirm, add_cube proceeds");
    // Dialog without an on-screen Confirm: honest reason, and
    // add_cube stays blocked until the dialog closes.
    var noConfirm = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
        new("add_2", "Text", X: 240, Y: 520, Width: 24, Height: 24),
        new("File Name", "Edit", "", X: 500, Y: 300, Width: 200, Height: 24),
        new("Create New Model", "Text", X: 500, Y: 340, Width: 140, Height: 16),
        new("Confirm", "Button", X: 700, Y: 1007, Width: 80, Height: 24),
    };
    var c3 = BlockbenchWorkflow.DecideNewProjectConfirm(
        noConfirm, 1366, 768);
    Check(!c3.ShouldConfirm && c3.Reason == "confirm_missing" &&
        c3.Dialog && c3.Button is null &&
        !BlockbenchWorkflow.DecideAddCube(noConfirm, "rocket",
            1366, 768).ShouldAdd,
        "v37 dialog w/o on-screen Confirm -> confirm_missing");
    // Hidden dialog: no confirm, does not block add_cube.
    var hidden = new List<BbElement>(editor) {
        new("File Name", "Edit", "", X: 500, Y: 1007, Width: 200, Height: 24),
        new("Format", "Text", X: 500, Y: 1050, Width: 60, Height: 16),
    };
    var c4 = BlockbenchWorkflow.DecideNewProjectConfirm(
        hidden, 1366, 768);
    Check(!c4.ShouldConfirm && !c4.Dialog &&
        BlockbenchWorkflow.DecideAddCube(hidden, "rocket",
            1366, 768).ShouldAdd,
        "v37 hidden dialog -> no confirm, add_cube unblocked");
}

// ---- v38: rename exact skip; ELEMENT visible scroll-only ----
{
    var exact = new List<BbElement> {
        new("visibility rocket", "ListItem", X: 20, Y: 600, Width: 200, Height: 24),
        new("ELEMENT", "Text", X: 1050, Y: 180, Width: 90, Height: 18),
        new("Name", "Text", X: 1050, Y: 220, Width: 50, Height: 16),
        new("", "Edit", "rocket", X: 1120, Y: 220, Width: 120, Height: 22),
    };
    Check(BlockbenchWorkflow.RenameAlreadyExact(exact,"rocket",1366,768),
        "v38 exact rocket -> skip rename typing");
    Check(!BlockbenchWorkflow.RenameAlreadyExact(
        new List<BbElement>{new("visibility rocketrocket","ListItem",X:20,Y:600,Width:220,Height:24)},
        "rocket",1366,768),
        "v38 rocketrocket not exact");
    Check(BlockbenchWorkflow.ElementPanelVisible(exact,1366,768),
        "v38 ELEMENT visible -> scroll only, no toggle click");
    Check(!BlockbenchWorkflow.ElementPanelVisible(
        new List<BbElement>{new("Tools","Text",X:1050,Y:180,Width:60,Height:18)},1366,768),
        "v38 no ELEMENT -> panel not visible");
    // Size fields found in snapshot taken after scroll
    var afterScroll = new List<BbElement>(exact) {
        new("Size","Text",X:1050,Y:420,Width:40,Height:16),
        new("","Edit","16",X:1100,Y:420,Width:50,Height:22),
        new("","Edit","16",X:1160,Y:420,Width:50,Height:22),
        new("","Edit","16",X:1220,Y:420,Width:50,Height:22),
    };
    Check(BlockbenchWorkflow.FindSizeFields(afterScroll,1366,768).Count>=2,
        "v38 size fields searched/found after scroll");
}

// ---- v39: outliner expand; name tab never blocks add ----
{
    var collapsed = new List<BbElement> {
        new("OUTLINER", "Text", X: 10, Y: 520, Width: 90, Height: 18),
        new("rocket - Blockbench", "TabItem", X: 700, Y: 30, Width: 180, Height: 24),
        new("rocket", "ListItem", X: 700, Y: 30, Width: 120, Height: 24),
        new("add_2", "Text", X: 240, Y: 520, Width: 24, Height: 24),
    };
    Check(BlockbenchWorkflow.FindOutlinerHeader(collapsed,1366,768)
            is { CenterX: < 683 },
        "v39 OUTLINER header found in left panel");
    Check(BlockbenchWorkflow.OutlinerPanelPoint(collapsed,1366,768).X < 683,
        "v39 outliner scroll point is left panel");
    Check(BlockbenchWorkflow.OutlinerCandidates(collapsed,"rocket",1366,768).Count==0,
        "v39 collapsed panel has no candidates -> expand route");
    var d = BlockbenchWorkflow.DecideAddCube(collapsed,"rocket",
        1366,768, alreadyAttempted:false, nameVerified:true);
    Check(d.ShouldAdd && d.Reason=="add_cube",
        "v39 name verified (tab) does not block add_cube");
    Check(!BlockbenchWorkflow.IsNameEvidenceElement(collapsed[2]),
        "v39 top tab row is not name evidence");
    var expanded = new List<BbElement>(collapsed) {
        new("visibility cube","ListItem",X:20,Y:600,Width:200,Height:24) };
    Check(BlockbenchWorkflow.OutlinerCandidates(expanded,"rocket",1366,768).Count>0,
        "v39 after expand candidates appear");
}

// ---- v40: screenshot geometry ----
{
    var shot = new List<BbElement> {
        new("rocket - Blockbench","TabItem",X:800,Y:5,Width:180,Height:24),
        new("mesh visibility","ListItem",X:200,Y:630,Width:800,Height:28),
        new("mesh visibility","ListItem",X:200,Y:660,Width:800,Height:28),
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18),
        new("Shading","Text",X:1060,Y:660,Width:70,Height:18),
        new("Flat","Button",X:1150,Y:650,Width:90,Height:28),
        new("Name","Text",X:1060,Y:700,Width:50,Height:16),
        new("","Edit","rocket",X:1120,Y:700,Width:120,Height:22),
    };
    Check(!BlockbenchWorkflow.RenameAlreadyExact(shot,"rocket",1366,768),
        "v40 tab/Name rocket does not skip mesh rename");
    Check(BlockbenchWorkflow.FindOutlinerElement(shot,"rocket",1366,768) is null &&
        BlockbenchWorkflow.DecideAddCube(shot,"rocket",1366,768).MeshOnly,
        "v40 mesh row y~645 skipped in favor of cuboid check");
    var pt = BlockbenchWorkflow.ElementPanelScrollPoint(1366,768);
    Check(pt.X >= 1150 && pt.Y >= 650 && pt.Y < 720,
        "v40 ELEMENT scroll point bottom-right x~1200 y~680");
    var scrolled = new List<BbElement>(shot) {
        new("Size","Text",X:1060,Y:640,Width:40,Height:16),
        new("","Edit","16",X:1100,Y:640,Width:50,Height:22),
        new("","Edit","16",X:1160,Y:640,Width:50,Height:22),
        new("","Edit","16",X:1220,Y:640,Width:50,Height:22),
    };
    Check(BlockbenchWorkflow.FindSizeFields(scrolled,1366,768).Count==3,
        "v40 Size fields found after ELEMENT scroll down");
}

// ---- v41: rename clear + ELEMENT drag up ----
{
    Check(BlockbenchWorkflow.RenameClearKeys.SequenceEqual(
            new[]{"home","shift+end","delete"}),
        "v41 rename clear Home+Shift+End+Delete");
    Check(BlockbenchWorkflow.IsRenameFieldEmpty(
            new BbElement("","Edit","",X:1100,Y:640,Width:100,Height:22)) &&
        !BlockbenchWorkflow.IsRenameFieldEmpty(
            new BbElement("","Edit","mesh",X:1100,Y:640,Width:100,Height:22)),
        "v41 verify empty before type");
    var shot = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18),
        new("Shading","Text",X:1060,Y:660,Width:70,Height:18),
    };
    var plan = BlockbenchWorkflow.ElementPanelDragPlan(shot,1366,768);
    Check(plan is { Count: > 2 } && plan[0].Y > plan[^1].Y + 100 &&
          plan[0].X > 683,
        "v41 ELEMENT splitter drag up plan");
    Check(BlockbenchWorkflow.ElementPanelDragPlan(
            new List<BbElement>(),1366,768) is null,
        "v41 no header -> no drag guess");
}


// ---- v42: Mesh has no Size -> add Cuboid via dropdown ----
{
    // Screenshot state: two mesh rows, ELEMENT Shading only.
    var meshOnly = new List<BbElement> {
        new("OUTLINER","Text",X:200,Y:570,Width:90,Height:18),
        new("add_2","Text",Id:1,X:206,Y:602,Width:23,Height:26),
        new("arrow_drop_down","Text",Id:2,X:232,Y:602,Width:18,Height:26),
        new("mesh visibility","ListItem",Id:3,X:200,Y:630,Width:800,Height:28),
        new("mesh visibility","ListItem",Id:4,X:200,Y:660,Width:800,Height:28),
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18),
        new("Shading","Text",X:1060,Y:660,Width:70,Height:18),
    };
    var d = BlockbenchWorkflow.DecideAddCube(meshOnly,"rocket",1366,768);
    Check(d.ShouldAdd && d.MeshOnly && !d.HasCube &&
          d.Reason=="mesh_only_add_cuboid",
        "v42 mesh-only -> add cuboid (mesh has no Size)");
    Check(BlockbenchWorkflow.FindCuboidRow(meshOnly,"rocket",1366,768) is null &&
          BlockbenchWorkflow.IsMeshRow(meshOnly[3]),
        "v42 mesh row is not a cuboid row");
    var dd = BlockbenchWorkflow.FindAddDropdownButton(
        meshOnly, meshOnly[1], 1366, 768);
    Check(dd?.Id==2, "v42 dropdown arrow beside add_2 found");
    var pt = BlockbenchWorkflow.AddDropdownPoint(meshOnly[1]);
    Check(pt.X > meshOnly[1].CenterX && pt.Y==meshOnly[1].CenterY,
        "v42 dropdown point right of add_2");
    // Dropdown menu: Cuboid/Add Cube exact, Add Mesh never.
    var menu = new List<BbElement> {
        new("Add Mesh","MenuItem",Id:1,X:220,Y:560,Width:140,Height:24),
        new("Add Group","MenuItem",Id:2,X:220,Y:535,Width:140,Height:24),
        new("Cuboid","MenuItem",Id:3,X:220,Y:510,Width:140,Height:24),
    };
    Check(BlockbenchWorkflow.FindCuboidMenuItem(menu,1366,768)?.Id==3,
        "v42 Cuboid menu item exact, Add Mesh ignored");
    Check(BlockbenchWorkflow.FindCuboidMenuItem(
            menu.Take(2).ToList(),1366,768) is null,
        "v42 no Cuboid item -> null, never Add Mesh");
    var menu2 = new List<BbElement> {
        new("add_2 Add Cube","ListItem",Id:5,X:220,Y:510,Width:160,Height:24) };
    Check(BlockbenchWorkflow.FindCuboidMenuItem(menu2,1366,768)?.Id==5,
        "v42 icon+Add Cube menu item found");
    // Add Mesh dialog detection + Cancel.
    var meshDialog = new List<BbElement> {
        new("Add Mesh","Text",X:500,Y:240,Width:100,Height:20),
        new("Shape","Text",X:500,Y:280,Width:60,Height:16),
        new("Cuboid","Text",X:580,Y:280,Width:80,Height:16),
        new("Diameter","Edit","0",X:600,Y:320,Width:80,Height:22),
        new("Height","Edit","8",X:600,Y:350,Width:80,Height:22),
        new("Cancel","Button",Id:9,X:560,Y:400,Width:90,Height:28),
        new("Confirm","Button",Id:10,X:670,Y:400,Width:90,Height:28),
    };
    Check(BlockbenchWorkflow.IsAddMeshDialog(meshDialog,1366,768) &&
          BlockbenchWorkflow.FindCancelButton(meshDialog,1366,768)?.Id==9,
        "v42 Add Mesh dialog -> Cancel, never Confirm mesh");
    Check(BlockbenchWorkflow.FindSizeFields(meshDialog,1366,768).Count<3,
        "v42 Diameter/Height are not Size fields");
    // After Cuboid added: cube row selected over mesh rows,
    // ELEMENT exposes Name + Size X/Y/Z.
    var withCuboid = new List<BbElement>(meshOnly) {
        new("cube visibility","ListItem",Id:6,X:200,Y:690,Width:800,Height:28),
        new("Name","Text",X:1060,Y:640,Width:50,Height:16),
        new("","Edit","cube",Id:7,X:1120,Y:640,Width:140,Height:22),
        new("Size","Text",X:1060,Y:670,Width:40,Height:16),
        new("","Edit","16",Id:8,X:1100,Y:670,Width:50,Height:22),
        new("","Edit","16",Id:9,X:1160,Y:670,Width:50,Height:22),
        new("","Edit","16",Id:10,X:1220,Y:670,Width:50,Height:22),
    };
    Check(BlockbenchWorkflow.FindCuboidRow(withCuboid,"rocket",1366,768)?.Id==6,
        "v42 cube row selected over mesh rows");
    Check(!BlockbenchWorkflow.DecideAddCube(withCuboid,"rocket",1366,768).ShouldAdd,
        "v42 cuboid present -> no second add");
    Check(BlockbenchWorkflow.FindSizeFields(withCuboid,1366,768).Count==3,
        "v42 ELEMENT Size fields exist for cuboid");
    // Rename SetValue exactness: cube -> rocket exact only.
    var nameField = BlockbenchWorkflow.FindNameField(withCuboid);
    Check(BlockbenchWorkflow.IsRenameSetValueField(nameField) &&
          !BlockbenchWorkflow.RenameValueExact(nameField,"rocket"),
        "v42 Name field is SetValue target, cube != rocket");
    var renamedField = new BbElement("","Edit","rocket",
        X:1120,Y:640,Width:140,Height:22);
    Check(BlockbenchWorkflow.RenameValueExact(renamedField,"rocket") &&
          !BlockbenchWorkflow.RenameValueExact(
              new BbElement("","Edit","rocketrocket",
                  X:1120,Y:640,Width:140,Height:22),"rocket"),
        "v42 SetValue readback exact, rocketrocket rejected");
    Check(!BlockbenchWorkflow.IsRenameSetValueField(
            new BbElement("File Name","Edit","rocket",
                X:500,Y:300,Width:200,Height:24)),
        "v42 File Name never SetValue rename target");
    // Mesh named rocket does not verify / skip cuboid rename.
    var meshRocket = new List<BbElement>(meshOnly) {
        new("rocket visibility","ListItem",Id:11,X:200,Y:690,Width:800,Height:28) };
    // (row above has no mesh token; make it a mesh row:)
    meshRocket[^1] = new BbElement("mesh rocket visibility","ListItem",
        Id:11,X:200,Y:690,Width:800,Height:28);
    Check(!BlockbenchWorkflow.RenameAlreadyExact(meshRocket,"rocket",1366,768),
        "v42 mesh rocket does not skip cuboid rename");
}

// ---- v43: "Adds a new cube" menu item + rename verify ----
{
    var menu = new List<BbElement> {
        new("Adds a new mesh","MenuItem",Id:1,X:220,Y:560,Width:160,Height:24),
        new("Adds a new group","MenuItem",Id:2,X:220,Y:535,Width:160,Height:24),
        new("Adds a new cube","MenuItem",Id:3,X:220,Y:510,Width:160,Height:24),
    };
    Check(BlockbenchWorkflow.FindCuboidMenuItem(menu,1366,768)?.Id==3,
        "v43 'Adds a new cube' menu item clicked, mesh/group ignored");
    Check(BlockbenchWorkflow.FindCuboidMenuItem(
            menu.Take(2).ToList(),1366,768) is null,
        "v43 adds mesh/group only -> null");
    var iconMenu = new List<BbElement> {
        new("add_2 Adds a new cube","ListItem",Id:4,X:220,Y:510,Width:180,Height:24) };
    Check(BlockbenchWorkflow.FindCuboidMenuItem(iconMenu,1366,768)?.Id==4,
        "v43 icon+Adds a new cube found");
    // After SetValue: field rocket, row still cube (lag) -> verified.
    var lag = new List<BbElement> {
        new("OUTLINER","Text",X:200,Y:570,Width:90,Height:18),
        new("cube visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28),
        new("Name","Text",X:1060,Y:640,Width:50,Height:16),
        new("","Edit","rocket",Id:6,X:1120,Y:640,Width:140,Height:22),
    };
    Check(!BlockbenchWorkflow.RenameVerifiedAfterSetValue(lag,"rocket",1366,768),
        "v44 SetValue field exact + row cube -> NOT verified until row commits");
    var meshOnly2 = new List<BbElement> {
        new("mesh visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28),
        new("Name","Text",X:1060,Y:640,Width:50,Height:16),
        new("","Edit","rocket",Id:6,X:1120,Y:640,Width:140,Height:22),
    };
    Check(!BlockbenchWorkflow.RenameVerifiedAfterSetValue(meshOnly2,"rocket",1366,768),
        "v43 mesh-only + rocket field -> not verified");
    lag[3] = new BbElement("","Edit","rocketrocket",Id:6,X:1120,Y:640,Width:140,Height:22);
    Check(!BlockbenchWorkflow.RenameVerifiedAfterSetValue(lag,"rocket",1366,768),
        "v43 rocketrocket field -> not verified");
    lag[1] = new BbElement("rocket visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28);
    lag[3] = new BbElement("","Edit","cube",Id:6,X:1120,Y:640,Width:140,Height:22);
    Check(BlockbenchWorkflow.RenameVerifiedAfterSetValue(lag,"rocket",1366,768),
        "v43 outliner row rocket -> verified");
}

// ---- v44: ELEMENT top panel scroll + row verify ----
{
    var top = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Shading","Text",X:1060,Y:150,Width:70,Height:18),
        new("Flat","Button",X:1150,Y:145,Width:90,Height:28),
        new("cube visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28),
    };
    var pt = BlockbenchWorkflow.ElementPanelScrollPoint(top,1366,768);
    Check(pt.X>=1150 && pt.X<=1250 && pt.Y>=140 && pt.Y<=190,
        "v44 ELEMENT y113-190 scroll point x~1200 y~160 not 675");
    Check(BlockbenchWorkflow.ElementPanelDragPlan(top,1366,768) is null,
        "v44 ELEMENT already top -> no splitter drag");
    var bottom = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18) };
    var pb = BlockbenchWorkflow.ElementPanelScrollPoint(bottom,1366,768);
    Check(pb.Y>=650 && pb.Y<720,
        "v44 ELEMENT bottom panel scroll point y~680");
    // Rename: field rocket, row cube -> false; row rocket -> true.
    var els = new List<BbElement> {
        new("cube visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28),
        new("Name","Text",X:1060,Y:150,Width:50,Height:16),
        new("","Edit","rocket",Id:6,X:1120,Y:150,Width:140,Height:22),
    };
    Check(!BlockbenchWorkflow.RenameVerifiedAfterSetValue(els,"rocket",1366,768),
        "v44 field exact row cube -> not verified");
    els[0] = new BbElement("rocket visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28);
    Check(BlockbenchWorkflow.RenameVerifiedAfterSetValue(els,"rocket",1366,768),
        "v44 row rocket after Enter/blur -> verified");
    els[0] = new BbElement("rocketrocket visibility","ListItem",Id:5,X:200,Y:640,Width:800,Height:28);
    Check(!BlockbenchWorkflow.RenameVerifiedAfterSetValue(els,"rocket",1366,768),
        "v44 row rocketrocket -> not verified");
}

// ---- v45: ELEMENT short top panel drag down + rename candidate ----
{
    var top = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Shading","Text",X:1060,Y:150,Width:70,Height:18),
        new("Flat","Button",X:1150,Y:145,Width:90,Height:28),
        new("Render Order","Text",X:1060,Y:172,Width:90,Height:18),
    };
    var plan = BlockbenchWorkflow.ElementPanelExpandDownPlan(top,1366,768);
    Check(plan is not null && plan[0].Y>=180 && plan[0].Y<=200 &&
        plan[^1].Y-plan[0].Y>=280,
        "v45 ELEMENT y113-190 bottom splitter dragged down ~300px");
    var bottom = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18) };
    Check(BlockbenchWorkflow.ElementPanelExpandDownPlan(bottom,1366,768) is null,
        "v45 ELEMENT bottom panel -> no drag-down");
    var els = new List<BbElement> {
        new("Filter tools...","Edit","rocket",Id:1,X:1060,Y:300,Width:200,Height:22),
        new("Diameter","Edit","0",Id:2,X:600,Y:500,Width:80,Height:22),
        new("File Name","Edit","rocketrocket",Id:3,X:600,Y:300,Width:160,Height:22),
        new("","Edit","rocketrocket",Id:4,X:1120,Y:575,Width:160,Height:22),
        new("Name","Text",X:1060,Y:150,Width:50,Height:16),
        new("","Edit","cube",Id:5,X:1120,Y:150,Width:140,Height:22),
    };
    var cand = BlockbenchWorkflow.FindRenameFieldCandidate(els,"rocket",1366,768);
    Check(cand is not null && cand.Id==4 && cand.CenterY==586,
        "v45 Edit rocketrocket @y586 chosen for SetValue, filter/file-name ignored");
    Check(BlockbenchWorkflow.FindRenameFieldCandidate(
        new List<BbElement>{ new("","Edit","cube",Id:9,X:100,Y:100,Width:100,Height:20) },
        "rocket",1366,768) is null,
        "v45 no target-valued Edit -> no candidate");
}

// ---- v46: ELEMENT scrolled down (Shading/Render Order), Size above ----
{
    // Screenshot: ELEMENT top-right, Shading/Render Order only,
    // MCP below it, Add Mesh dialog open, rocket cube rows.
    var shot = new List<BbElement> {
        new("Add Mesh","Text",X:440,Y:108,Width:100,Height:20),
        new("Shape","Text",X:440,Y:160,Width:60,Height:16),
        new("Diameter","Edit","0",X:550,Y:195,Width:80,Height:22),
        new("Height","Edit","8",X:550,Y:230,Width:80,Height:22),
        new("Confirm","Button",Id:20,X:730,Y:275,Width:90,Height:28),
        new("Cancel","Button",Id:21,X:830,Y:275,Width:90,Height:28),
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Shading","Text",X:1060,Y:150,Width:70,Height:18),
        new("Flat","Button",X:1150,Y:145,Width:90,Height:28),
        new("Render Order","Text",X:1060,Y:185,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:215,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:255,Width:50,Height:18),
        new("rocket visibility","ListItem",Id:22,X:200,Y:640,Width:800,Height:28),
        new("rocket visibility","ListItem",Id:23,X:200,Y:670,Width:800,Height:28),
    };
    Check(BlockbenchWorkflow.IsAddMeshDialog(shot,1366,768) &&
          BlockbenchWorkflow.FindCancelButton(shot,1366,768)?.Id==21,
        "v46 Add Mesh dialog open -> Cancel first, never Confirm");
    Check(BlockbenchWorkflow.ElementPanelScrolledDown(shot,1366,768),
        "v46 Shading/Render Order without Size -> panel scrolled down");
    Check(BlockbenchWorkflow.ElementPanelScrollNotches(shot,1366,768)==5,
        "v46 Size above -> scroll UP +5 inside ELEMENT");
    var sp = BlockbenchWorkflow.ElementPanelScrollPoint(shot,1366,768);
    Check(sp.X>1050 && sp.Y>=140 && sp.Y<=190,
        "v46 scroll point inside top-right ELEMENT");
    var plan = BlockbenchWorkflow.ElementPanelExpandDownPlan(shot,1366,768);
    Check(plan is not null && plan[0].Y<250,
        "v46 drag-down splitter from ELEMENT bottom, not MCP y295");
    Check(BlockbenchWorkflow.FindCuboidRow(shot,"rocket",1366,768) is not null &&
          BlockbenchWorkflow.RenameAlreadyExact(shot,"rocket",1366,768),
        "v46 rocket cube rows -> rename already exact, skip typing");
    // After scrolling up: Name/Position visible, Size just below.
    var top = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Name","Text",X:1060,Y:145,Width:50,Height:16),
        new("Position","Text",X:1060,Y:180,Width:70,Height:16),
    };
    Check(!BlockbenchWorkflow.ElementPanelScrolledDown(top,1366,768) &&
          BlockbenchWorkflow.ElementPanelScrollNotches(top,1366,768)==-3,
        "v46 Name/Position without Size -> small scroll down -3");
    // Size exposed: no longer scrolled down.
    var sized = new List<BbElement>(shot) {
        new("Size","Text",X:1060,Y:145,Width:40,Height:16),
        new("","Edit","16",Id:30,X:1100,Y:145,Width:50,Height:22),
        new("","Edit","16",Id:31,X:1160,Y:145,Width:50,Height:22),
        new("","Edit","16",Id:32,X:1220,Y:145,Width:50,Height:22),
    };
    Check(!BlockbenchWorkflow.ElementPanelScrolledDown(sized,1366,768),
        "v46 Size visible -> not scrolled down");
    var bare = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18) };
    Check(BlockbenchWorkflow.ElementPanelScrollNotches(bare,1366,768)==-5,
        "v46 no section labels -> scroll down -5 (v40 fold case)");
}

// ---- v47: drag MCP splitter down to expand short ELEMENT ----
{
    // Screenshot: ELEMENT y113 Render Order only, MCP y190.
    var shot = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:150,Width:90,Height:18),
        new("Auto","Text",X:1165,Y:150,Width:40,Height:18),
        new("MCP","Text",X:1060,Y:190,Width:50,Height:18),
        new("Sessions (0)","Text",X:1080,Y:260,Width:100,Height:18),
        new("rocket visibility","ListItem",Id:40,X:200,Y:640,Width:800,Height:28),
    };
    Check(BlockbenchWorkflow.FindMcpPanelHeader(shot,1366,768)?.CenterY==199,
        "v47 MCP header found directly below ELEMENT");
    var plan = BlockbenchWorkflow.ElementPanelExpandViaMcpPlan(shot,1366,768);
    Check(plan is not null && plan[0].Y>=180 && plan[0].Y<200 &&
          plan[^1].Y-plan[0].Y>=300 && plan[0].X>1050,
        "v47 drag MCP splitter down ~350px to expand ELEMENT");
    Check(BlockbenchWorkflow.ElementPanelScrolledDown(shot,1366,768) &&
          BlockbenchWorkflow.ElementPanelScrollNotches(shot,1366,768)==5,
        "v47 after expand, Render Order only -> scroll up for Size");
    var named = new List<BbElement>(shot) {
        new("Name","Text",X:1060,Y:145,Width:50,Height:16),
        new("Position","Text",X:1060,Y:180,Width:70,Height:16) };
    named.RemoveAll(e=>e.Name=="Render Order");
    Check(BlockbenchWorkflow.ElementPanelScrollNotches(named,1366,768)==-3,
        "v47 after expand, Name/Position -> scroll down small for Size");
    var noMcp = shot.Where(e=>e.Name!="MCP").ToList();
    Check(BlockbenchWorkflow.ElementPanelExpandViaMcpPlan(noMcp,1366,768) is null,
        "v47 no MCP below -> no MCP drag");
    var far = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:500,Width:50,Height:18) };
    Check(BlockbenchWorkflow.ElementPanelExpandViaMcpPlan(far,1366,768) is null,
        "v47 MCP far below -> not the ELEMENT splitter");
    var bottom = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:620,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:690,Width:50,Height:18) };
    Check(BlockbenchWorkflow.ElementPanelExpandViaMcpPlan(bottom,1366,768) is null,
        "v47 bottom ELEMENT -> no MCP drag");
}

// ---- v48: click ELEMENT + PageUp/Home, scrollbar thumb up ----
{
    var shot = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:150,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:190,Width:50,Height:18),
    };
    var pt = BlockbenchWorkflow.ElementPanelClickPoint(shot,1366,768);
    Check(pt is not null && pt.Value.Y>140 && pt.Value.Y<190 &&
          pt.Value.X>1050 && pt.Value.X<1250,
        "v48 click point inside ELEMENT content, not header");
    Check(BlockbenchWorkflow.ElementPanelTopKeys.SequenceEqual(
            new[]{"pageup","home","pageup"}),
        "v48 keys pageup,home,pageup");
    var thumb = BlockbenchWorkflow.ElementPanelScrollbarUpPlan(shot,1366,768);
    Check(thumb is not null && thumb[0].X>=1350 &&
          thumb[0].Y>150 && thumb[^1].Y<170 &&
          thumb[0].Y-thumb[^1].Y>=30,
        "v48 scrollbar thumb dragged up at right edge");
    Check(BlockbenchWorkflow.ElementPanelClickPoint(
            new List<BbElement>(),1366,768) is null &&
          BlockbenchWorkflow.ElementPanelScrollbarUpPlan(
            new List<BbElement>(),1366,768) is null,
        "v48 no ELEMENT header -> no click/thumb guess");
}

// ---- v49: headless no capsule/white square, pointer kept ----
Check(!HeadlessUi.ShowCapsule(headless: true) &&
      HeadlessUi.ShowCapsule(headless: false),
    "v49 headless hides capsule, GUI shows it");
Check(HeadlessUi.ShowPointer(headless: true) &&
      HeadlessUi.ShowPointer(headless: false),
    "v49 pointer kept in headless and GUI");
Check(!HeadlessUi.CreateWebView(headless: true),
    "v49 headless creates no WebView white square");

// ---- v50: close MCP panel compressing ELEMENT ----
{
    var shot = new List<BbElement> {
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("more_vert","Text",X:1128,Y:112,Width:18,Height:18),
        new("Render Order","Text",X:1060,Y:150,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:190,Width:50,Height:18),
        new("more_vert","Text",X:1093,Y:190,Width:18,Height:18),
        new("View","ListItem",X:300,Y:20,Width:50,Height:20),
    };
    Check(BlockbenchWorkflow.McpCompressesElement(shot,1366,768),
        "v50 MCP below short ELEMENT, no Size -> compresses");
    var btn = BlockbenchWorkflow.FindMcpPanelMenuButton(shot,1366,768);
    Check(btn is not null && Math.Abs(btn.CenterY-199)<=14 &&
          btn.CenterX>1090,
        "v50 MCP row more_vert, not ELEMENT more_vert y112");
    var menu = new List<BbElement>(shot) {
        new("Pop Out Panel","ListItem",X:1050,Y:220,Width:140,Height:22),
        new("Close Panel","ListItem",X:1050,Y:246,Width:140,Height:22),
    };
    Check(BlockbenchWorkflow.FindClosePanelMenuItem(menu,1366,768)
            ?.Name=="Close Panel",
        "v50 Close Panel menu item found exact");
    Check(BlockbenchWorkflow.FindClosePanelMenuItem(shot,1366,768) is null,
        "v50 no menu open -> no close item guess");
    Check(BlockbenchWorkflow.FindViewMenu(shot,1366,768)?.Name=="View",
        "v50 View menu fallback found");
    var viewMenu = new List<BbElement>(shot) {
        new("Reset Project","ListItem",X:300,Y:80,Width:160,Height:22),
        new("Reset Layout","ListItem",X:300,Y:106,Width:160,Height:22),
    };
    Check(BlockbenchWorkflow.FindResetLayoutMenuItem(viewMenu,1366,768)
            ?.Name=="Reset Layout",
        "v50 Reset Layout only, bare Reset Project rejected");
    var noMcp = shot.Where(e=>e.Name!="MCP").ToList();
    Check(!BlockbenchWorkflow.McpCompressesElement(noMcp,1366,768) &&
          BlockbenchWorkflow.FindMcpPanelMenuButton(noMcp,1366,768) is null,
        "v50 no MCP -> nothing to close");
}


// ---- v51: Help > Reset Layout (official wiki), not View ----
{
    var shot = new List<BbElement> {
        new("File","ListItem",X:80,Y:20,Width:40,Height:20),
        new("View","ListItem",X:300,Y:20,Width:50,Height:20),
        new("Help","ListItem",X:360,Y:20,Width:50,Height:20),
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:150,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:190,Width:50,Height:18),
    };
    Check(BlockbenchWorkflow.ElementCompressedNoSize(shot,1366,768),
        "v51 compressed ELEMENT no Size -> reset layout");
    Check(BlockbenchWorkflow.FindHelpMenu(shot,1366,768)?.Name=="Help",
        "v51 Help menu found top-left, not View");
    var helpMenu = new List<BbElement>(shot) {
        new("Reset Project","ListItem",X:360,Y:80,Width:160,Height:22),
        new("Reset Interface","ListItem",X:360,Y:106,Width:160,Height:22),
        new("Reset Layout","ListItem",X:360,Y:132,Width:160,Height:22),
    };
    Check(BlockbenchWorkflow.FindResetLayoutMenuItem(helpMenu,1366,768)
            ?.Name=="Reset Layout",
        "v51 exact Reset Layout wins in Help menu");
    // Tall ELEMENT lower down: room to scroll, no reset.
    var tall = new List<BbElement> {
        new("Help","ListItem",X:360,Y:20,Width:50,Height:20),
        new("ELEMENT","Text",X:1060,Y:420,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:600,Width:90,Height:18),
    };
    Check(!BlockbenchWorkflow.ElementCompressedNoSize(tall,1366,768),
        "v51 tall ELEMENT -> no layout reset");
    // No ELEMENT header -> nothing to reset for.
    Check(!BlockbenchWorkflow.ElementCompressedNoSize(
            shot.Where(e=>e.Name!="ELEMENT").ToList(),1366,768) &&
          BlockbenchWorkflow.FindHelpMenu(
            shot.Where(e=>e.Name!="Help").ToList(),1366,768) is null,
        "v51 no ELEMENT/Help -> no guess");
}

// ---- v52: TRANSFORM|ELEMENT tabs after Help reset ----
{
    // Post-reset: tabs in one header row, TRANSFORM active,
    // no Size exposed yet, MCP gone/compressed strip gone.
    var tabs = new List<BbElement> {
        new("Transform","ListItem",X:180,Y:20,Width:70,Height:20),
        new("Help","ListItem",X:360,Y:20,Width:50,Height:20),
        new("TRANSFORM","Text",X:1060,Y:113,Width:100,Height:18),
        new("ELEMENT","Text",X:1180,Y:113,Width:90,Height:18),
    };
    Check(BlockbenchWorkflow.HasTransformElementTabs(tabs,1366,768) &&
          BlockbenchWorkflow.FindElementTab(tabs,1366,768)
              ?.CenterX > 1180,
        "v52 ELEMENT tab found beside TRANSFORM tab");
    Check(!BlockbenchWorkflow.ElementCompressedNoSize(tabs,1366,768),
        "v52 tabs present -> never reset again");
    // Lone ELEMENT header (pre-reset compressed strip): no tab.
    var strip = new List<BbElement> {
        new("Transform","ListItem",X:180,Y:20,Width:70,Height:20),
        new("ELEMENT","Text",X:1060,Y:113,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:150,Width:90,Height:18),
        new("MCP","Text",X:1060,Y:190,Width:50,Height:18),
    };
    Check(BlockbenchWorkflow.FindElementTab(strip,1366,768) is null &&
          BlockbenchWorkflow.ElementCompressedNoSize(strip,1366,768),
        "v52 lone ELEMENT + menu Transform -> still compressed, reset allowed");
    // TRANSFORM far away / different row is not a tab pair.
    var far = new List<BbElement> {
        new("TRANSFORM","Text",X:60,Y:113,Width:100,Height:18),
        new("ELEMENT","Text",X:1180,Y:113,Width:90,Height:18),
    };
    Check(BlockbenchWorkflow.FindElementTab(far,1366,768) is null,
        "v52 distant TRANSFORM is not ELEMENT's tab pair");
    // After clicking ELEMENT, Size row exposed (fields>=2):
    // tab logic must not interfere / reset stays off.
    var opened = new List<BbElement>(tabs) {
        new("Size","Text",X:1060,Y:200,Width:50,Height:18),
        new("","Edit",X:1120,Y:198,Width:50,Height:22,Value:"16"),
        new("","Edit",X:1180,Y:198,Width:50,Height:22,Value:"16"),
        new("","Edit",X:1240,Y:198,Width:50,Height:22,Value:"16"),
    };
    Check(BlockbenchWorkflow.FindSizeFields(opened,1366,768).Count>=2 &&
          !BlockbenchWorkflow.ElementCompressedNoSize(opened,1366,768),
        "v52 ELEMENT tab opened -> Size fields, no reset");
}


// ---- v53: Size in TRANSFORM tab, ELEMENT=Render Order ----
{
    var tabs = new List<BbElement> {
        new("Transform","ListItem",X:180,Y:20,Width:70,Height:20),
        new("TRANSFORM","Text",X:1060,Y:113,Width:100,Height:18),
        new("ELEMENT","Text",X:1180,Y:113,Width:90,Height:18),
        new("Render Order","Text",X:1060,Y:150,Width:90,Height:18),
    };
    var tab = BlockbenchWorkflow.FindTransformTab(tabs,1366,768);
    Check(tab is not null && tab.CenterX < 1180 &&
          tab.CenterY > 60,
        "v53 TRANSFORM tab found (not menu, not ELEMENT)");
    Check(BlockbenchWorkflow.FindTransformTab(
            tabs.Where(e=>e.Name!="ELEMENT").ToList(),
            1366,768) is null,
        "v53 lone TRANSFORM header -> no tab guess");
    Check(BlockbenchWorkflow.FindTransformTab(
            tabs.Where(e=>e.Name!="TRANSFORM").ToList(),
            1366,768) is null,
        "v53 ELEMENT only -> no TRANSFORM tab");
    var opened = new List<BbElement>(tabs) {
        new("Position","Text",X:1060,Y:170,Width:60,Height:18),
        new("Size","Text",X:1060,Y:200,Width:50,Height:18),
        new("","Edit",X:1120,Y:198,Width:50,Height:22,Value:"16"),
        new("","Edit",X:1180,Y:198,Width:50,Height:22,Value:"16"),
        new("","Edit",X:1240,Y:198,Width:50,Height:22,Value:"16"),
        new("Pivot","Text",X:1060,Y:230,Width:50,Height:18),
        new("Rotation","Text",X:1060,Y:260,Width:60,Height:18),
    };
    Check(BlockbenchWorkflow.FindSizeFields(opened,1366,768)
              .Count >= 2,
        "v53 TRANSFORM opened -> Size fields found");
}

// ---- v54: TRANSFORM Position only, Size below fold ----
{
    var tabs = new List<BbElement> {
        new("TRANSFORM","Text",X:1060,Y:113,Width:100,Height:18),
        new("ELEMENT","Text",X:1180,Y:113,Width:90,Height:18),
        new("Position","Text",X:1060,Y:170,Width:60,Height:18),
        new("","Edit",X:1120,Y:168,Width:50,Height:22,Value:"0"),
        new("","Edit",X:1180,Y:168,Width:50,Height:22,Value:"8"),
        new("","Edit",X:1240,Y:168,Width:50,Height:22,Value:"0"),
    };
    Check(BlockbenchWorkflow.TransformPositionOnly(tabs,1366,768),
        "v54 Position only -> scroll down needed");
    Check(BlockbenchWorkflow.FindSizeFields(tabs,1366,768).Count==0 &&
          BlockbenchWorkflow.FindStrictSizeFields(tabs,1366,768).Count==0,
        "v54 Position row is not Size fields");
    var pt = BlockbenchWorkflow.TransformPanelScrollPoint(tabs,1366,768);
    Check(pt.X>1000 && pt.Y>170 && pt.Y<400 &&
          BlockbenchWorkflow.TransformScrollDownNotches<0,
        "v54 scroll point inside TRANSFORM, wheel down");
    var scrolled = new List<BbElement>(tabs) {
        new("Size","Text",X:1060,Y:220,Width:50,Height:18),
        new("","Edit",X:1120,Y:218,Width:50,Height:22,Value:"16"),
        new("","Edit",X:1180,Y:218,Width:50,Height:22,Value:"16"),
        new("","Edit",X:1240,Y:218,Width:50,Height:22,Value:"16"),
    };
    Check(!BlockbenchWorkflow.TransformPositionOnly(scrolled,1366,768) &&
          BlockbenchWorkflow.FindStrictSizeFields(scrolled,1366,768).Count==3 &&
          BlockbenchWorkflow.FindSizeFields(scrolled,1366,768)
              .Select(f=>f.Value).SequenceEqual(new[]{"16","16","16"}),
        "v54 after scroll Size label+3 fields, stop");
    Check(!BlockbenchWorkflow.TransformPositionOnly(
            tabs.Where(e=>e.Name!="ELEMENT").ToList(),1366,768),
        "v54 no tab pair -> no transform scroll guess");
}


// ---- v55: snapshot cap + numeric-name Size fields + scroll cap ----
{
    Check(BlockbenchWorkflow.SnapshotMaxElements==800 &&
          BlockbenchWorkflow.SnapshotBudgetMs>=1600 &&
          BlockbenchWorkflow.TransformScrollMaxSteps==2 &&
          BlockbenchWorkflow.PanelLoopMaxSteps==4,
        "v55 snapshot 800/budget, scroll loops capped total");
    // Live shape: TRANSFORM Size 2,2,2 as Group name="2",
    // Value empty; Position -1,0,-1 above it.
    var live = new List<BbElement> {
        new("TRANSFORM","Text",X:1060,Y:113,Width:100,Height:18),
        new("ELEMENT","Text",X:1180,Y:113,Width:90,Height:18),
        new("Position","Text",X:1060,Y:145,Width:60,Height:18),
        new("-1","Group",X:1120,Y:143,Width:50,Height:22),
        new("0","Group",X:1180,Y:143,Width:50,Height:22),
        new("-1","Group",X:1240,Y:143,Width:50,Height:22),
        new("Size","Text",X:1060,Y:175,Width:50,Height:18),
        new("2","Group",X:1120,Y:173,Width:50,Height:22),
        new("2","Group",X:1180,Y:173,Width:50,Height:22),
        new("2","Group",X:1240,Y:173,Width:50,Height:22),
        new("Pivot Point","Text",X:1060,Y:205,Width:80,Height:18),
        new("0","Group",X:1120,Y:203,Width:50,Height:22),
        new("0","Group",X:1180,Y:203,Width:50,Height:22),
        new("0","Group",X:1240,Y:203,Width:50,Height:22),
    };
    Check(BlockbenchWorkflow.FindStrictSizeFields(live,1366,768)
              .Count==3 &&
          BlockbenchWorkflow.FindSizeFields(live,1366,768)
              .Select(f=>BlockbenchWorkflow.NumericValue(f))
              .SequenceEqual(new double?[]{2,2,2}) &&
          !BlockbenchWorkflow.TransformPositionOnly(live,1366,768),
        "v55 Group name=2 Size fields found, Position excluded");
    Check(BlockbenchTaskState.SizeFieldValues(live)
              .SequenceEqual(new[]{2.0,2.0,2.0}),
        "v55 SizeFieldValues reads numeric-name fields");
    // Wide numeric container / FPS-like text is not a field.
    var junk = new List<BbElement> {
        new("60","Group",X:900,Y:700,Width:300,Height:22),
        new("16","Text",X:200,Y:100,Width:50,Height:18),
    };
    Check(!BlockbenchWorkflow.IsNumericField(junk[0]),
        "v55 wide numeric container is not a Size field");
    // Right-panel note: Size+numeric survive 30 filler texts.
    var filler = Enumerable.Range(0,30).Select(i =>
        new BbElement($"filler{i}","Text",X:1060,Y:130+i*5,
            Width:90,Height:18)).ToList();
    var note = BlockbenchWorkflow.RightPanelCandidatesNote(
        filler.Concat(live).ToList(),1366,768);
    Check(note.Contains("Size") && note.Contains("Group:2"),
        "v55 right_panel note prioritises Size/numeric fields");
}


// ---- v56: glyph-glued exact row verifies; partial resize does not ----
{
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    List<BbElement> Live(string row, string y) => new() {
        new(row, "ListItem", X: 1050, Y: 600, Width: 300, Height: 28),
        new("TRANSFORM","Text",X:1060,Y:113,Width:100,Height:18),
        new("ELEMENT","Text",X:1180,Y:113,Width:90,Height:18),
        new("Size","Text",X:1060,Y:175,Width:50,Height:18),
        new("4","Group",X:1120,Y:173,Width:50,Height:22),
        new(y,"Group",X:1180,Y:173,Width:50,Height:22),
        new("4","Group",X:1240,Y:173,Width:50,Height:22),
    };
    // Live row: glyph+rocket+glyphs+visibility, no spaces.
    var exact = Live("\uF1B2rocket\uF08D\uF0CA\uF0C1visibility", "4");
    Check(BlockbenchWorkflow.HasExactToken(exact[0].Name, "rocket") &&
          BlockbenchWorkflow.RenameAlreadyExact(exact,"rocket",1366,768) &&
          bb.NameVerified(exact,1366,768),
        "v56 glyph-glued exact rocket row is name verified");
    Check(bb.Verified(exact, new[]{2.0,2,2}, 1366, 768) &&
          bb.Missing(exact, new[]{2.0,2,2}, 1366, 768) == "",
        "v56 name+resize verified -> workflow terminates, no model");
    // v55 partial: 4x2x4 from 2x2x2 must NOT verify.
    var partial = Live("\uF1B2rocket\uF08D\uF0CA\uF0C1visibility", "2");
    Check(bb.NameVerified(partial,1366,768) &&
          !bb.SizeVerified(partial, new[]{2.0,2,2}) &&
          !bb.Verified(partial, new[]{2.0,2,2}, 1366, 768) &&
          bb.Missing(partial, new[]{2.0,2,2}, 1366, 768)
              .Contains("size"),
        "v56 4x2x4 partial resize not verified, Y fallback needed");
    Check(!BlockbenchWorkflow.RenameAlreadyExact(
            Live("\uF1B2rocketrocket\uF08Dvisibility","4"),
            "rocket",1366,768) &&
          !BlockbenchWorkflow.RenameAlreadyExact(
            Live("\uF1B2mesh\uF08Dvisibility","4"),
            "rocket",1366,768),
        "v56 rocketrocket/mesh glyph rows still not exact");
}

// ---- v57: Ctrl+A in Size Y deselects all (0/3) ----
{
    // Clear keys are field-local only: no ctrl+a (deselect
    // all), no bare delete (removes element if focus lost).
    Check(BlockbenchWorkflow.ResizeTypingClearKeys
              .SequenceEqual(new[] { "home", "shift+end" }) &&
          !BlockbenchWorkflow.ResizeTypingClearKeys
              .Any(k => k.Contains("ctrl") || k == "delete"),
        "v57 resize clear keys home+shift+end, never ctrl+a/delete");
    // Deselection witness: 0/N with N>0 only.
    List<BbElement> Counter(string s) => new() {
        new(s, "Text", X: 1240, Y: 580, Width: 50, Height: 18) };
    Check(BlockbenchWorkflow.SelectionDeselected(Counter("0 / 3")) &&
          BlockbenchWorkflow.SelectionDeselected(Counter("0/1")) &&
          !BlockbenchWorkflow.SelectionDeselected(Counter("1 / 3")) &&
          !BlockbenchWorkflow.SelectionDeselected(Counter("3 / 3")) &&
          !BlockbenchWorkflow.SelectionDeselected(Counter("0 / 0")) &&
          !BlockbenchWorkflow.SelectionDeselected(Counter("60 FPS")),
        "v57 SelectionDeselected only on 0/N counter");
    // Model prompt + gate: no ctrl+a for Size.
    var bb = new BlockbenchTaskState(
        "افتح Blockbench وكبر المكعب");
    var note = bb.PromptNote();
    Check(note.Contains("NEVER press ctrl+a in a Size field") &&
          !note.Contains("(ctrl+a before"),
        "v57 prompt forbids ctrl+a in Size fields");
    var els = new List<BbElement>();
    Check(bb.Validate(new DesktopAction("press",
              Keys: "ctrl+a"), els)?.Contains(
              "blocked:blockbench_resize") == true &&
          bb.Validate(new DesktopAction("press",
              Keys: "home"), els) is null,
        "v57 gate blocks model ctrl+a on resize-only task");
    // Rename+resize: ctrl+a stays legal for the name field.
    var both = new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره");
    Check(both.Validate(new DesktopAction("press",
              Keys: "ctrl+a"), els) is null,
        "v57 ctrl+a still allowed when rename pending");
}


// ---- v58: search mention != BB edit; CapCut container vision ----
{
    Check(!new BlockbenchTaskState(
        "افتح جوجل كروم وابحث في جوجل عن Blockbench واضغط اول نتيجة").IsEdit,
        "v58 Chrome search about Blockbench is not BB edit");
    Check(!new BlockbenchTaskState(
        "search google for Blockbench resize").IsEdit,
        "v58 search mention with resize word still not BB edit");
    Check(new BlockbenchTaskState(
        "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره").IsEdit,
        "v58 real BB cube edit still policy");
    // CapCut Continue: only Window container under point -> accept.
    Check(VisionVerifyPolicy.IsContainerOnly(new[] {
            ("CapCut", "Window", 1366, 738) }, 1366, 768),
        "v58 CapCut Window container accepts vision click");
    Check(VisionVerifyPolicy.IsContainerOnly(new[] {
            ("CapCut", "Pane", 1200, 700),
            ("CapCut", "Window", 1366, 738) }, 1366, 768),
        "v58 pane+window chain container only");
    // Specific mismatched element still rejects.
    Check(!VisionVerifyPolicy.IsContainerOnly(new[] {
            ("Delete", "Button", 120, 40),
            ("CapCut", "Window", 1366, 738) }, 1366, 768),
        "v58 specific Button mismatch still rejected");
    Check(!VisionVerifyPolicy.IsContainerOnly(new[] {
            ("Tools", "Group", 200, 40),
            ("Blockbench", "Window", 1366, 738) }, 1366, 768),
        "v58 small named group not container-only");
    Check(!VisionVerifyPolicy.IsContainerOnly(
            Array.Empty<(string,string,int,int)>(), 1366, 768),
        "v58 empty chain not container-only");
}


// ---- v59: CapCut text workflow + Chrome first-result done ----
{
    Check(CapCutWorkflow.IsAddTextLabel("Add text") &&
          CapCutWorkflow.IsDefaultTextLabel("Default text") &&
          !CapCutWorkflow.IsAddTextLabel("Default text"),
        "v59 Add text / Default text labels exact");
    var empty = new List<BbElement>();
    Check(!CapCutWorkflow.TextElementAppeared(empty, "مرحبا"),
        "v59 empty timeline: no text element");
    var field = new List<BbElement> {
        new("Text", "Edit", Value: "Default text",
            X: 900, Y: 200, Width: 200, Height: 30) };
    Check(CapCutWorkflow.TextElementAppeared(field, "مرحبا") &&
          CapCutWorkflow.FindTextEditField(field, "مرحبا") is not null,
        "v59 edit field = element appeared");
    Check(CapCutWorkflow.TextElementAppeared(empty, "مرحبا",
              new[] { "Default text" }),
        "v59 OCR placeholder = element appeared");
    // Placeholder alone never verifies requested text.
    Check(!CapCutWorkflow.TextVerified(field, "مرحبا",
              new[] { "Default text" }),
        "v59 Default text does not verify مرحبا");
    Check(CapCutWorkflow.TextVerified(empty, "مرحبا",
              new[] { "مرحبا" }) &&
          CapCutWorkflow.TextVerified(new List<BbElement> {
              new("مرحبا", "Text") }, "مرحبا"),
        "v59 target verified via OCR or UIA");
    var req = "افتح جوجل كروم وابحث في جوجل عن Blockbench واضغط اول نتيجة";
    Check(SearchResultPolicy.FirstResultAsked(req) &&
          SearchResultPolicy.IsSearchTitle(
              "Blockbench - بحث Google‏ - Google Chrome") &&
          SearchResultPolicy.ShouldTerminate(req,
              "Blockbench - بحث Google‏ - Google Chrome",
              "Blockbench - Google Chrome", true),
        "v59 search click navigates away -> code terminate");
    Check(!SearchResultPolicy.ShouldTerminate(req,
              "Blockbench - بحث Google‏ - Google Chrome",
              "Blockbench - بحث Google‏ - Google Chrome", true) &&
          !SearchResultPolicy.ShouldTerminate(req,
              "Blockbench - بحث Google‏ - Google Chrome",
              "Blockbench - Google Chrome", false) &&
          !SearchResultPolicy.ShouldTerminate(
              "ابحث في جوجل عن Blockbench",
              "Blockbench - بحث Google‏ - Google Chrome",
              "Blockbench - Google Chrome", true),
        "v59 no terminate: same title / no click / not asked");
}

// ---- v60: CapCut drag tile first, OCR split words ----
{
    var words = new List<CapCutWorkflow.OcrWord> {
        new("Add", 25, 100, 30, 12), new("text", 60, 100, 35, 12),
        new("Default", 140, 130, 55, 14),
        new("text", 200, 130, 35, 14) };
    var tile = CapCutWorkflow.FindDefaultTextTile(words, 1366, 768);
    Check(tile is not null && tile.Value.X > 140 &&
          tile.Value.X < 260 && tile.Value.Y is > 120 and < 160,
        "v60 split Default+text tile found in left panel");
    var below = new List<CapCutWorkflow.OcrWord> {
        new("Default", 150, 120, 55, 14),
        new("text", 165, 140, 35, 14) };
    Check(CapCutWorkflow.FindDefaultTextTile(below, 1366, 768)
              is not null,
        "v60 Default above text tile found");
    Check(CapCutWorkflow.FindDefaultTextTile(
              new List<CapCutWorkflow.OcrWord> {
                  new("Default", 700, 130, 55, 14),
                  new("text", 760, 130, 35, 14) }, 1366, 768) is null,
        "v60 player Default is not the tile");
    Check(CapCutWorkflow.TileGeometryPoint(1366, 768) == (170, 140) &&
          CapCutWorkflow.TimelinePoint(1366, 768).Y > 600,
        "v60 tile geometry + timeline drop");
    Check(!CapCutWorkflow.TextAppearedOutsidePanel(words, "مرحبا", 1366),
        "v60 tile in panel does not count as appeared");
    Check(CapCutWorkflow.TextAppearedOutsidePanel(
              new List<CapCutWorkflow.OcrWord> {
                  new("Default", 650, 260, 80, 20) }, "مرحبا", 1366),
        "v60 Default in player = appeared");
}


// ---- v61: CapCut right-panel edit box + organic result gate ----
{
    // Right panel Basic box: split Default+text at x~85% y~20%.
    var words = new List<CapCutWorkflow.OcrWord> {
        new("Default", 650, 260, 80, 20),
        new("text", 740, 260, 45, 20),
        new("Default", 1120, 145, 60, 14),
        new("text", 1185, 145, 35, 14) };
    var box = CapCutWorkflow.FindRightPanelEditBox(words, 1366, 768);
    Check(box is not null && box.Value.X > 1100 &&
          box.Value.Y is > 130 and < 175,
        "v61 right-panel Default text box found, player copy ignored");
    Check(CapCutWorkflow.FindRightPanelEditBox(
              new List<CapCutWorkflow.OcrWord> {
                  new("Default", 650, 260, 80, 20),
                  new("text", 740, 260, 45, 20) }, 1366, 768) is null,
        "v61 player Default text is not the edit box");
    Check(CapCutWorkflow.FindRightPanelEditBox(
              new List<CapCutWorkflow.OcrWord> {
                  new("Default text", 1150, 150, 90, 14) },
              1366, 768) is not null,
        "v61 right-panel phrase Default text found");
    var geo = CapCutWorkflow.RightPanelEditPoint(1366, 768);
    Check(geo.X > 1366 * 2 / 3 && geo.Y < 768 / 3,
        "v61 geometry fallback right panel upper");
    // UIA field preference: right-panel Edit wins over left Edit.
    var fields = new List<BbElement> {
        new("Search text", "Edit", X: 40, Y: 100,
            Width: 160, Height: 28),
        new("", "Edit", Value: "Default text", X: 1040, Y: 140,
            Width: 260, Height: 32) };
    var picked = CapCutWorkflow.FindTextEditField(
        fields, "مرحبا", 1366);
    Check(picked is not null && picked.CenterX > 1366 * 2 / 3,
        "v61 right-panel UIA edit field preferred");

    var req = "ابحث في جوجل عن Blockbench واضغط اول نتيجة";
    var search = "Blockbench - بحث Google‏ - Google Chrome";
    Check(SearchResultPolicy.IsDownloadOrAdLabel("Download") &&
          SearchResultPolicy.IsDownloadOrAdLabel("blockbench.zip") &&
          SearchResultPolicy.IsDownloadOrAdLabel("تنزيل الآن") &&
          SearchResultPolicy.IsDownloadOrAdLabel("Sponsored") &&
          !SearchResultPolicy.IsDownloadOrAdLabel(
              "Blockbench - Free 3D model editor") &&
          !SearchResultPolicy.IsDownloadOrAdLabel("WPS Office"),
        "v61 download/ad labels rejected, organic titles pass");
    Check(SearchResultPolicy.ValidateClick(req, search,
              "Download for Windows") is not null &&
          SearchResultPolicy.ValidateClick(req, search,
              "Blockbench", null,
              "https://example.com/app.zip") is not null &&
          SearchResultPolicy.ValidateClick(req, search,
              "Blockbench - Free 3D model editor") is null &&
          SearchResultPolicy.ValidateClick(
              "ابحث في جوجل عن Blockbench", search,
              "Download") is null,
        "v61 gate blocks download click only for first-result task");
    Check(SearchResultPolicy.PromptNote(req)
              .Contains("ORGANIC") &&
          SearchResultPolicy.PromptNote("افتح كروم") == "",
        "v61 prompt note only for first-result tasks");
    Check(SearchResultPolicy.ShouldTerminate(req, search,
              "Blockbench - Google Chrome", true),
        "v61 terminate when title leaves search");
}

{
    // v62 Office deterministic parse/verify.
    var w = OfficeWorkflow.ParseWord(
        "افتح وورد واكتب عنوان تقرير اليوم وكبره ولونه احمر واكتب فقرة تحته");
    Check(w is not null && w.Title == "تقرير اليوم" &&
          w.Color == "Red" && w.Enlarge && w.Body.Length > 0,
        "v62 word ar parse title/color/body");
    var w2 = OfficeWorkflow.ParseWord(
        "open Word and write title Daily report and make it bigger");
    Check(w2 is not null && w2.Title.StartsWith("Daily"),
        "v62 word en parse");
    Check(OfficeWorkflow.ParseWord("افتح وورد") is null,
        "v62 word open-only no task");

    var x = OfficeWorkflow.ParseExcel(
        "افتح اكسل وسوي جدول مصاريف فيه الاسم والمبلغ وحط ثلاث صفوف واحسب المجموع");
    Check(x is not null && x.Headers[0] == "الاسم" &&
          x.Headers[1] == "المبلغ" && x.Rows.Length == 3 &&
          x.Sum && x.Total == 600 &&
          x.SumFormula == "=SUM(B2:B4)",
        "v62 excel ar parse headers/rows/sum");
    var x2 = OfficeWorkflow.ParseExcel(
        "open Excel make a table with 5 rows and sum");
    Check(x2 is not null && x2.Rows.Length == 5 && x2.Total == 1500,
        "v62 excel en parse");

    var startEls = new List<BbElement>
    {
        new("Blank document", "ListItem", X: 100, Y: 100,
            Width: 200, Height: 150),
    };
    Check(OfficeWorkflow.FindBlank(startEls, false) is not null &&
          !OfficeWorkflow.WordEditorReady(startEls),
        "v62 blank document start screen not editor");
    var docEls = new List<BbElement>
    {
        new("", "Document", Value: w!.Title + " " + w.Body,
            X: 200, Y: 200, Width: 600, Height: 500),
    };
    Check(OfficeWorkflow.WordEditorReady(docEls) &&
          w is not null && OfficeWorkflow.WordVerified(docEls, w),
        "v62 word verified from document text");
    Check(w is not null &&
          !OfficeWorkflow.WordVerified(startEls, w),
        "v62 word unverified on start screen");

    var gridEls = new List<BbElement>
    {
        new("Name Box", "Edit", X: 50, Y: 150, Width: 100, Height: 24),
        new("الاسم", "DataItem", X: 50, Y: 200, Width: 80, Height: 20),
        new("المبلغ", "DataItem", X: 140, Y: 200, Width: 80, Height: 20),
        new("", "DataItem", Value: "100", X: 140, Y: 220, Width: 80, Height: 20),
        new("", "DataItem", Value: "200", X: 140, Y: 240, Width: 80, Height: 20),
        new("", "DataItem", Value: "300", X: 140, Y: 260, Width: 80, Height: 20),
        new("طعام", "DataItem", X: 50, Y: 220, Width: 80, Height: 20),
        new("مواصلات", "DataItem", X: 50, Y: 240, Width: 80, Height: 20),
        new("تسوق", "DataItem", X: 50, Y: 260, Width: 80, Height: 20),
        new("المجموع", "DataItem", X: 50, Y: 280, Width: 80, Height: 20),
        new("", "DataItem", Value: "600", X: 140, Y: 280, Width: 80, Height: 20),
    };
    Check(OfficeWorkflow.ExcelGridReady(gridEls) &&
          x is not null && OfficeWorkflow.ExcelVerified(gridEls, x),
        "v62 excel verified from cell values");
    Check(x is not null &&
          !OfficeWorkflow.ExcelVerified(gridEls.Take(2).ToList(), x),
        "v62 excel unverified without cells");
}

{
    // v63 Excel polluted A1 + Word full-request routing.
    var reqW = "افتح وورد واكتب عنوان تقرير اليوم وكبره ولونه احمر واكتب فقرة تحته";
    var reqX = "افتح اكسل وسوي جدول مصاريف فيه الاسم والمبلغ وحط ثلاث صفوف واحسب المجموع";
    Check(OfficeWorkflow.IsOfficeTask(reqW) &&
          OfficeWorkflow.IsWordTask(reqW) &&
          OfficeWorkflow.IsOfficeTask(reqX) &&
          !OfficeWorkflow.IsOfficeTask("افتح وورد") &&
          !OfficeWorkflow.IsOfficeTask("افتح كروم وابحث عن Blockbench"),
        "v63 full office request detected, open-only/browser not");
    var clauses2 = Compound.SplitClauses(reqW);
    Check(clauses2.Count >= 2 &&
          clauses2.All(c => OfficeWorkflow.IsOfficeClause(c)) &&
          !OfficeWorkflow.IsOfficeClause("افتح كروم"),
        "v63 word clauses2 belong to office task, chrome does not");
    var x = OfficeWorkflow.ParseExcel(reqX);
    var polluted = new List<BbElement>
    {
        new("Name Box", "Edit", Value: "A1", X: 50, Y: 150, Width: 100, Height: 24),
        new("", "DataItem", Value: "الاسمالاسالمبلغ{tab}طعام100", X: 50, Y: 200, Width: 300, Height: 20),
        new("طعام", "DataItem", X: 50, Y: 220, Width: 80, Height: 20),
        new("", "DataItem", Value: "100", X: 140, Y: 220, Width: 80, Height: 20),
        new("مواصلات", "DataItem", X: 50, Y: 240, Width: 80, Height: 20),
        new("", "DataItem", Value: "200", X: 140, Y: 240, Width: 80, Height: 20),
        new("تسوق", "DataItem", X: 50, Y: 260, Width: 80, Height: 20),
        new("", "DataItem", Value: "300", X: 140, Y: 260, Width: 80, Height: 20),
        new("المجموع", "DataItem", X: 50, Y: 280, Width: 80, Height: 20),
        new("", "DataItem", Value: "600", X: 140, Y: 280, Width: 80, Height: 20),
        // Formula-bar Edit containing exact headers must not count.
        new("Formula Bar", "Edit", Value: "الاسم", X: 200, Y: 150, Width: 300, Height: 24),
    };
    Check(x is not null && !OfficeWorkflow.ExcelVerified(polluted, x) &&
          OfficeWorkflow.ExcelMissing(polluted, x).Contains("الاسم") &&
          OfficeWorkflow.ExcelMissing(polluted, x).Contains("المبلغ"),
        "v63 polluted A1 substring/formula bar never verifies headers");
    var clean = polluted.Skip(2).ToList();
    clean.Insert(0, new("الاسم", "DataItem", X: 50, Y: 200, Width: 80, Height: 20));
    clean.Insert(1, new("المبلغ", "DataItem", X: 140, Y: 200, Width: 80, Height: 20));
    Check(x is not null && x.SumLabel == "المجموع" &&
          OfficeWorkflow.ExcelVerified(clean, x),
        "v63 clean sheet exact headers/rows/total verifies");
    Check(!HeadlessArgs.IsSuccess(
              "done: typed 34 chars into Word (verified=False)") &&
          Compound.StepStatus(
              "done: typed 34 chars into Word (verified=False)") == "failed" &&
          HeadlessArgs.IsSuccess(
              "done: typed 34 chars into Word (verified=True)"),
        "v63 verified=False never ok in headless/compound");
    var w = OfficeWorkflow.ParseWord(reqW);
    var startWithTitle = new List<BbElement>
    {
        new("Blank document", "ListItem", Value: "تقرير اليوم هذه فقرة مكتوبة",
            X: 100, Y: 100, Width: 200, Height: 150),
    };
    Check(w is not null &&
          !OfficeWorkflow.WordVerified(startWithTitle, w),
        "v63 word title in Blank list does not verify");
}


{
    // v64 Word format-before-typing + OCR verification.
    var w = OfficeWorkflow.ParseWord(
        "افتح وورد واكتب عنوان تقرير اليوم وكبره ولونه احمر واكتب فقرة تحته");
    Check(w is not null && OfficeWorkflow.FormatBeforeTyping(w),
        "v64 enlarge+color formats before typing title");
    var plain = OfficeWorkflow.ParseWord("open Word write title Hello");
    Check(plain is not null &&
          OfficeWorkflow.FormatBeforeTyping(plain) == plain.Enlarge,
        "v64 format-before-typing follows enlarge/color only");
    var docEls = new List<BbElement>
    {
        // Live shape: Page 1 content Edit, empty UIA value.
        new("Page 1 content", "Edit", Value: "",
            X: 200, Y: 200, Width: 600, Height: 500),
        new("Font Size", "Edit", Value: "28",
            X: 300, Y: 100, Width: 50, Height: 24),
    };
    var smallBlack = new List<CapCutWorkflow.OcrWord>
    {
        new("اليوم", 500, 300, 60, 16),
        new("تقرير", 580, 300, 55, 16),
        new("هذه", 600, 340, 35, 15),
        new("فقرة", 540, 340, 40, 15),
        new("مكتوبة", 470, 340, 60, 15),
        new("تحت", 420, 340, 35, 15),
    };
    Check(w is not null &&
          OfficeWorkflow.WordVerifiedOcr(smallBlack, w) &&
          !OfficeWorkflow.TitleLooksLarge(smallBlack, w) &&
          !OfficeWorkflow.WordVerifiedFull(docEls, smallBlack, w),
        "v64 OCR title/body present but 12pt height never verifies despite size edit 28");
    var large = smallBlack
        .Select(x => x.Height == 16 ? x with { Height = 38 } : x)
        .ToList();
    Check(w is not null &&
          OfficeWorkflow.TitleOcrHeight(large, w) == 38 &&
          OfficeWorkflow.WordVerifiedFull(docEls, large, w),
        "v64 large OCR title + body verifies with empty UIA value");
    Check(w is not null &&
          !OfficeWorkflow.OcrTextPresent(smallBlack, "عنوان آخر") &&
          OfficeWorkflow.OcrTokenWords(large, w.Title).Count == 2,
        "v64 OCR token presence order-free, absent title rejected");
}

{
    // v65 clean doc, main-button colour, body small, red pixels.
    var w = OfficeWorkflow.ParseWord(
        "افتح وورد واكتب عنوان تقرير اليوم وكبره ولونه احمر واكتب فقرة تحته");
    var docEls = new List<BbElement>
    {
        new("Page 1 content", "Edit", Value: "",
            X: 200, Y: 200, Width: 600, Height: 500),
    };
    List<CapCutWorkflow.OcrWord> Words(int th, int bh) => new()
    {
        new("اليوم", 500, 300, 90, th), new("تقرير", 610, 300, 80, th),
        new("هذه", 600, 360, 35, bh), new("فقرة", 540, 360, 40, bh),
        new("مكتوبة", 470, 360, 60, bh), new("تحت", 420, 360, 35, bh),
    };
    Check(w is not null && OfficeWorkflow.BodySize == 12 &&
          OfficeWorkflow.ParagraphLooksSmall(Words(38, 15), w) &&
          OfficeWorkflow.WordVerifiedFull(docEls, Words(38, 15), w),
        "v65 title large + paragraph small verifies");
    Check(w is not null &&
          !OfficeWorkflow.ParagraphLooksSmall(Words(38, 38), w) &&
          !OfficeWorkflow.WordVerifiedFull(docEls, Words(38, 38), w),
        "v65 paragraph inherited 28pt never verifies");
    var region = w is null ? null
        : OfficeWorkflow.TitleRegion(Words(38, 15), w);
    Check(region is not null && region.Value.X <= 500 &&
          region.Value.W >= 190 && region.Value.H >= 38,
        "v65 title region bounds OCR title words");
    Check(OfficeWorkflow.IsRedPixel(255, 0, 0) &&
          OfficeWorkflow.IsRedPixel(200, 30, 30) &&
          !OfficeWorkflow.IsRedPixel(255, 255, 255) &&
          !OfficeWorkflow.IsRedPixel(0, 0, 0) &&
          w is not null && OfficeWorkflow.TitleLooksRed(500, w) &&
          !OfficeWorkflow.TitleLooksRed(5, w),
        "v65 red pixel check separates red title from white/black");
    var fc = new BbElement("Font Color", "Button", Value: "Red",
        X: 400, Y: 100, Width: 40, Height: 24);
    Check(OfficeWorkflow.FontColorMainApplies(fc, "Red") &&
          !OfficeWorkflow.FontColorMainApplies(fc, "Automatic") &&
          !OfficeWorkflow.FontColorMainApplies(null, "Red"),
        "v65 font colour main button only when value matches");
}

{
    // v67 colour path never skips silently (v66: title 37px,
    // body 12px, red_pixels=0, no font_color log).
    var w = OfficeWorkflow.ParseWord(
        "افتح وورد واكتب عنوان تقرير اليوم وكبره ولونه احمر واكتب فقرة تحته");
    // Button under UIA name variants the exact search missed.
    foreach (var name in new[] { "Font Color", "Font Colour",
             "Font Color Red", "Text Color", "لون الخط" })
    {
        var els = new List<BbElement>
        {
            new(name, "SplitButton", Value: "Red",
                X: 400, Y: 100, Width: 40, Height: 24),
        };
        Check(OfficeWorkflow.FindFontColorButton(els) is not null,
            $"v67 font color button found as '{name}'");
    }
    // Main + arrow as two elements: rightmost (arrow) wins, and
    // the arrow point is the right edge, not the centre.
    var split = new List<BbElement>
    {
        new("Font Color", "Button", X: 400, Y: 100,
            Width: 24, Height: 24),
        new("Font Color", "Button", X: 424, Y: 100,
            Width: 14, Height: 24),
    };
    var fc = OfficeWorkflow.FindFontColorButton(split);
    Check(fc is not null && fc.X == 424 &&
          OfficeWorkflow.DropdownArrowPoint(fc).X >= 434,
        "v67 split button arrow element + right-edge point");
    // Disabled match still returned (host logs it, keytips run).
    var disabled = new List<BbElement>
    {
        new("Font Color", "Button", Enabled: false,
            X: 400, Y: 100, Width: 40, Height: 24),
    };
    Check(OfficeWorkflow.FindFontColorButton(disabled)
              is { Enabled: false } &&
          OfficeWorkflow.RibbonColorCandidates(disabled)
              .Any(c => c.Contains("disabled")),
        "v67 disabled font color button logged not skipped");
    Check(OfficeWorkflow.FindFontColorButton(
              new List<BbElement>()) is null,
        "v67 missing button is null (host logs candidates+keytips)");
    // Palette swatch by name/tooltip; Dark Red is not Red.
    var palette = new List<BbElement>
    {
        new("Theme Colors", "Text", X: 380, Y: 140,
            Width: 100, Height: 16),
        new("Dark Red", "Button", X: 380, Y: 300,
            Width: 20, Height: 20),
        new("Red", "Button", X: 402, Y: 300,
            Width: 20, Height: 20),
        new("", "Button", Value: "أحمر", X: 424, Y: 300,
            Width: 20, Height: 20),
        new("Automatic", "Button", X: 380, Y: 120,
            Width: 180, Height: 22),
    };
    Check(OfficeWorkflow.PaletteOpened(palette),
        "v67 palette open detected from Theme Colors label");
    var sw = OfficeWorkflow.FindColorSwatch(palette, "Red", 420, 112);
    Check(sw is not null && sw.Name == "Red",
        "v67 red swatch by exact name, Dark Red rejected");
    Check(OfficeWorkflow.FindColorSwatch(
              palette.Where(e => e.Name != "Red").ToList(),
              "Red", 420, 112)?.Value == "أحمر",
        "v67 red swatch by Arabic tooltip value");
    Check(OfficeWorkflow.FindColorSwatch(palette, "Automatic",
              420, 112)?.Name == "Automatic",
        "v67 automatic swatch for body reset");
    // Geometry fallback: 7 rows x 10 unnamed squares, Red is
    // 2nd of the Standard (7th) row; fewer rows never guesses.
    var grid = new List<BbElement>();
    for (var r = 0; r < 7; r++)
        for (var c = 0; c < 10; c++)
            grid.Add(new BbElement("", "Button",
                X: 380 + c * 22, Y: 160 + r * 22,
                Width: 20, Height: 20));
    var geo = OfficeWorkflow.FindStandardRedByGeometry(grid, 420, 112);
    Check(geo is not null && geo.X == 402 && geo.Y == 160 + 6 * 22,
        "v67 geometry red = standard row second square");
    Check(OfficeWorkflow.FindStandardRedByGeometry(
              grid.Take(60).ToList(), 420, 112) is null,
        "v67 geometry refuses incomplete palette");
    // v66 exact state must trigger colour retry on selection.
    Check(w is not null &&
          OfficeWorkflow.NeedsColorRetry(0, w, titlePresent: true) &&
          !OfficeWorkflow.NeedsColorRetry(500, w, true) &&
          !OfficeWorkflow.NeedsColorRetry(0, w, false),
        "v67 red_pixels=0 with title present retries colour");
}

{
    // v68 visually perfect Word rejected by exact Arabic OCR
    // (title37 body12 red721, ocr=False full=False), format
    // retry broke it. Composite visual accept + no retry.
    var w = OfficeWorkflow.ParseWord(
        "افتح وورد واكتب عنوان تقرير اليوم وكبره ولونه احمر واكتب فقرة تحته");
    var docEls = new List<BbElement>
    {
        new("Page 1 content", "Edit", Value: "",
            X: 200, Y: 200, Width: 600, Height: 500),
        new("12 كلمة", "Text", X: 100, Y: 730,
            Width: 80, Height: 20),
    };
    // Live shape: title joined into one OCR word, body letters
    // misread (مكتوب/تحث) — exact OCR fails, fuzzy covers.
    var live = new List<CapCutWorkflow.OcrWord>
    {
        new("تقريراليوم", 480, 300, 190, 37),
        new("هذه", 600, 360, 35, 12), new("فقرة", 540, 360, 40, 12),
        new("مكتوب", 470, 360, 55, 12), new("تحث", 420, 360, 35, 12),
    };
    Check(w is not null &&
          !OfficeWorkflow.WordVerifiedOcr(live, w) &&
          !OfficeWorkflow.WordVerifiedFull(docEls, live, w) &&
          OfficeWorkflow.OcrCoverage(live, w.Title) == 1 &&
          OfficeWorkflow.HeightsOk(live, w) &&
          OfficeWorkflow.WordVerifiedVisual(docEls, live, w, 721),
        "v68 live title37/body12/red721 accepts despite exact OCR false");
    Check(w is not null &&
          !OfficeWorkflow.ShouldFormatRetry(live, w, 721, false) &&
          OfficeWorkflow.ShouldFormatRetry(live, w, 0, false),
        "v68 red+heights ok never format-retries, red missing does");
    Check(OfficeWorkflow.OcrTokenFuzzyMatch("تقرير", "تقريراليوم") &&
          OfficeWorkflow.OcrTokenFuzzyMatch("اليوم", "يوم") &&
          OfficeWorkflow.OcrTokenFuzzyMatch("تحت", "تحث") &&
          OfficeWorkflow.OcrTokenFuzzyMatch("مكتوبة", "مكتوب") &&
          !OfficeWorkflow.OcrTokenFuzzyMatch("تقرير", "مواصلات"),
        "v68 arabic OCR fuzzy joined/al-drop/misread, unrelated rejected");
    var expectedCount = w is not null ? OfficeWorkflow.ExpectedWordCount(w) : 0;
    Check(w is not null &&
          expectedCount > 0 &&
          OfficeWorkflow.StatusWordCount(docEls) == expectedCount &&
          OfficeWorkflow.WordCountMatches(docEls, w) &&
          OfficeWorkflow.StatusWordCount(new List<BbElement>
          {
              new("١١ كلمة", "Text", X: 0, Y: 730, Width: 80, Height: 20),
          }) == 11 &&
          OfficeWorkflow.StatusWordCount(new List<BbElement>
          {
              new("Words: 11", "Text", X: 0, Y: 730, Width: 80, Height: 20),
          }) == 11 &&
          OfficeWorkflow.StatusWordCount(new List<BbElement>()) is null,
        "v68 status word count ar/en/arabic-indic, absent is null");
    // Body OCR mostly garbled: word count substitutes coverage.
    var garbledBody = new List<CapCutWorkflow.OcrWord>
    {
        new("تقريراليوم", 480, 300, 190, 37),
        new("هذه", 600, 360, 35, 12), new("xyz", 540, 360, 40, 12),
        new("abc", 470, 360, 55, 12),
    };
    Check(w is not null &&
          OfficeWorkflow.WordVerifiedVisual(docEls, garbledBody, w, 721) &&
          !OfficeWorkflow.WordVerifiedVisual(
              docEls.Take(1).ToList(), garbledBody, w, 721),
        "v68 word count substitutes garbled body, absent count does not");
    // Wrong shape still rejected: no red, body large, title small.
    var bodyLarge = live.Select(x => x.Height == 12
        ? x with { Height = 37 } : x).ToList();
    var titleSmall = live.Select(x => x.Height == 37
        ? x with { Height = 14 } : x).ToList();
    Check(w is not null &&
          !OfficeWorkflow.WordVerifiedVisual(docEls, live, w, 0) &&
          !OfficeWorkflow.WordVerifiedVisual(docEls, bodyLarge, w, 721) &&
          !OfficeWorkflow.WordVerifiedVisual(docEls, titleSmall, w, 721) &&
          OfficeWorkflow.ShouldFormatRetry(bodyLarge, w, 721, false),
        "v68 visual rejects no-red/body-large/title-small, retry allowed");
}


// ---- v69 deterministic house canvas geometry ----
{
    // Live shape: left grey tool panel, white canvas right,
    // dark toolbar on top. Model drags at x~470 hit the panel.
    const int W = 342, H = 192; // 1366x768 sampled /4
    var px = new List<DrawCanvas.Rgb>();
    for (var y = 0; y < H; y++)
        for (var x = 0; x < W; x++)
            px.Add(y < 30 ? new DrawCanvas.Rgb(45, 45, 48)
                : x < 110 ? new DrawCanvas.Rgb(120, 120, 125)
                : new DrawCanvas.Rgb(255, 255, 255));
    var canvas = DrawCanvas.FindWhiteCanvas(px, W, H, step: 4);
    Check(canvas is not null && canvas.X >= 440 &&
          canvas.Y >= 120 && canvas.Right > 1300,
        "v69 white canvas found right of grey panel");
    var house = new DrawTaskState(
        "افتح الرسام وارسم بيت بسقف أحمر وباب أزرق");
    Check(house.IsHouseTemplate && !house.ShouldTerminate,
        "v69 house template needs pixel verification");
    var geom = DrawCanvas.HouseGeometry(canvas!);
    Check(geom.Count == 3 && geom.All(g =>
              canvas!.Contains(g.Box.X, g.Box.Y) &&
              canvas.Contains(g.Box.Right - 1, g.Box.Bottom - 1)) &&
          geom[1].Box.Bottom <= geom[0].Box.Y + 4 &&
          geom[2].Box.X > geom[0].Box.X &&
          geom[2].Box.Right < geom[0].Box.Right,
        "v69 body/roof/door geometry inside canvas, roof on body");
    Check(geom.All(g => DrawCanvas.ShapePoints(g).All(pt =>
              canvas!.Contains(pt.X, pt.Y))),
        "v69 every drag point inside canvas, none on grey panel");
    // Blank canvas: no colour pixels, never verified.
    Check(!DrawCanvas.ColorsVerified(
              new Dictionary<string, int> { ["red"] = 0, ["blue"] = 0 },
              new Dictionary<string, int> { ["red"] = 0, ["blue"] = 0 },
              new[] { "red", "blue" }) &&
          DrawCanvas.ColorsVerified(
              new Dictionary<string, int> { ["red"] = 0, ["blue"] = 0 },
              new Dictionary<string, int> { ["red"] = 900, ["blue"] = 300 },
              new[] { "red", "blue" }) &&
          !DrawCanvas.ColorsVerified(
              new Dictionary<string, int> { ["red"] = 0, ["blue"] = 0 },
              new Dictionary<string, int> { ["red"] = 900, ["blue"] = 0 },
              new[] { "red", "blue" }),
        "v69 red+blue pixels required, blank/one-colour rejected");
    Check(DrawCanvas.IsColorPixel("red", new DrawCanvas.Rgb(237, 28, 36)) &&
          DrawCanvas.IsColorPixel("blue", new DrawCanvas.Rgb(0, 162, 232)) &&
          DrawCanvas.IsColorPixel("blue", new DrawCanvas.Rgb(63, 72, 204)) &&
          !DrawCanvas.IsColorPixel("red", new DrawCanvas.Rgb(120, 120, 125)) &&
          !DrawCanvas.IsColorPixel("blue", new DrawCanvas.Rgb(255, 255, 255)),
        "v69 colour pixels incl aqua blue, grey/white match nothing");
    // UIA canvas element + combine intersection.
    var els = new List<BbElement>
    {
        new("Brushes", "Button", X: 0, Y: 100, Width: 400, Height: 40),
        new("Canvas", "Document", X: 430, Y: 110,
            Width: 920, Height: 620),
    };
    var uia = DrawCanvas.FindCanvasElement(els, 1366, 768);
    var combined = DrawCanvas.Combine(canvas, uia);
    Check(uia is not null && uia.X == 430 &&
          combined is not null && combined.X >= 440 &&
          combined.Y >= 120,
        "v69 UIA canvas found, combined stays off grey panel");
    // Model drags + visible change alone no longer terminate.
    house.Observe(new[]
    {
        new DesktopAction("drag", Shape: "rectangle", Label: "body"),
        new DesktopAction("click", Label: "أحمر"),
        new DesktopAction("drag", Shape: "triangle", Label: "roof"),
        new DesktopAction("click", Label: "أزرق"),
        new DesktopAction("drag", Shape: "rectangle", Label: "door"),
    }, new[] { true, true, true, true, true }, visibleChange: true);
    Check(house.Phase == DrawPhase.Drawn && !house.ShouldTerminate,
        "v69 house visible_change alone does not terminate");
    house.MarkPixelVerified();
    Check(house.ShouldTerminate,
        "v69 house terminates on in-canvas colour pixels");
}


// ---- v70 pencil/thickness/distribution (3 blobs live) ----
{
    var els = new List<BbElement>
    {
        new("Oil brush", "ListItem", X: 20, Y: 120, Width: 60, Height: 60),
        new("Watercolour brush", "ListItem", X: 90, Y: 120, Width: 60, Height: 60),
        new("Pencil", "ListItem", X: 160, Y: 120, Width: 60, Height: 60),
        new("Thickness", "Text", X: 20, Y: 300, Width: 80, Height: 20),
        new("", "Slider", Value: "50", X: 20, Y: 330, Width: 200, Height: 24),
    };
    var pencil = DrawCanvas.FindPencilTool(els);
    var thick = DrawCanvas.FindThicknessControl(els);
    Check(pencil?.Name == "Pencil" &&
          DrawCanvas.ThicknessValue(thick) == 50 &&
          !DrawCanvas.ThicknessOk(thick) &&
          DrawCanvas.ThicknessOk(thick! with { Value = "5" }),
        "v70 pencil chosen over oil brush, thickness 50 not ok, 5 ok");
    var pt = DrawCanvas.ThicknessPoint(thick!);
    Check(pt.X < thick!.X + thick.Width / 5 && pt.Y == thick.CenterY,
        "v70 thickness track point near left for value 5");
    var named = DrawCanvas.FindThicknessControl(new List<BbElement>
    {
        new("السمك", "Slider", Value: "50", X: 0, Y: 0, Width: 180, Height: 24),
    });
    Check(named is not null && DrawCanvas.ThicknessValue(named) == 50,
        "v70 arabic thickness slider found");
    // Dense slow stroke: max gap between consecutive points small.
    var geom = DrawCanvas.HouseGeometry(
        new DrawCanvas.Rect(440, 120, 900, 620));
    var pts = DrawCanvas.ShapePoints(geom[0]);
    var maxGap = 0.0;
    for (var i = 1; i < pts.Count; i++)
        maxGap = Math.Max(maxGap, Math.Sqrt(
            Math.Pow(pts[i].X - pts[i - 1].X, 2) +
            Math.Pow(pts[i].Y - pts[i - 1].Y, 2)));
    var planEvents = DragStroke.Plan(pts);
    var heldMoves = planEvents
        .SkipWhile(e => e.Kind != DragStroke.Kind.Down).Skip(1)
        .TakeWhile(e => e.Kind == DragStroke.Kind.Move).ToList();
    var maxDragGap = 0.0;
    for (var i = 1; i < heldMoves.Count; i++)
        maxDragGap = Math.Max(maxDragGap, Math.Sqrt(
            Math.Pow(heldMoves[i].X - heldMoves[i - 1].X, 2) +
            Math.Pow(heldMoves[i].Y - heldMoves[i - 1].Y, 2)));
    Check(pts.Count > 100 && heldMoves.Count > 250 && maxDragGap <= 4.5,
        "v70 shape points dense (gap<=4.5px) for a real stroke");
    // Distribution: thin red roof outline vs 3 red blobs.
    const int W = 683, H = 384, Step = 2; // 1366x768 /2
    List<DrawCanvas.Rgb> Blank() =>
        Enumerable.Repeat(new DrawCanvas.Rgb(255, 255, 255),
            W * H).ToList();
    void Stamp(List<DrawCanvas.Rgb> px, int cx, int cy, int r,
        DrawCanvas.Rgb c)
    {
        for (var y = Math.Max(0, cy - r); y < Math.Min(H, cy + r); y++)
            for (var x = Math.Max(0, cx - r); x < Math.Min(W, cx + r); x++)
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r)
                    px[y * W + x] = c;
    }
    var roof = geom[1];
    var red = new DrawCanvas.Rgb(237, 28, 36);
    var outline = Blank();
    foreach (var q in DrawCanvas.ShapePoints(roof))
        Stamp(outline, q.X / Step, q.Y / Step, 2, red);
    var evOutline = DrawCanvas.AnalyzeShape(
        outline, W, H, Step, roof, "red");
    var blobs = Blank();
    Stamp(blobs, roof.Box.X / Step + 20, roof.Box.Bottom / Step - 15, 25, red);
    Stamp(blobs, (roof.Box.X + roof.Box.Width / 2) / Step,
        roof.Box.Y / Step + 20, 25, red);
    Stamp(blobs, roof.Box.Right / Step - 20,
        roof.Box.Bottom / Step - 15, 25, red);
    var evBlobs = DrawCanvas.AnalyzeShape(
        blobs, W, H, Step, roof, "red");
    Check(!evOutline.Verified && evOutline.Coverage > 0.8 &&
          evOutline.FillRatio < 0.20,
        "v84 outline alone not verified: fill required");
    Check(!evBlobs.Verified && evBlobs.Count > 1000 &&
          evBlobs.Coverage < 0.55,
        "v70 three thick blobs rejected despite big colour count");
}


// ---- v72 canvas after blobs / maximize+retry host ----
{
    const int W = 342, H = 192; // 1366x768 sampled /4
    List<DrawCanvas.Rgb> Scene()
    {
        var px = new List<DrawCanvas.Rgb>();
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
                px.Add(y < 30 ? new DrawCanvas.Rgb(45, 45, 48)
                    : x < 110 ? new DrawCanvas.Rgb(120, 120, 125)
                    : new DrawCanvas.Rgb(255, 255, 255));
        return px;
    }
    void Blob(List<DrawCanvas.Rgb> px, int cx, int cy, int r,
        DrawCanvas.Rgb c)
    {
        for (var y = Math.Max(0, cy - r);
             y < Math.Min(H, cy + r); y++)
            for (var x = Math.Max(0, cx - r);
                 x < Math.Min(W, cx + r); x++)
                if ((x - cx) * (x - cx) +
                    (y - cy) * (y - cy) <= r * r)
                    px[y * W + x] = c;
    }
    // v71 live shape: big black/red/cyan blobs already stamped
    // on the canvas split every white run they touch.
    var blobbed = Scene();
    Blob(blobbed, 170, 80, 28, new DrawCanvas.Rgb(237, 28, 36));
    Blob(blobbed, 245, 125, 30, new DrawCanvas.Rgb(10, 10, 10));
    Blob(blobbed, 305, 70, 26, new DrawCanvas.Rgb(0, 200, 220));
    // White button on the grey panel must not stretch the rect.
    for (var y = 60; y < 80; y++)
        for (var x = 20; x < 60; x++)
            blobbed[y * W + x] = new DrawCanvas.Rgb(255, 255, 255);
    var found = DrawCanvas.FindWhiteCanvas(blobbed, W, H, step: 4);
    Check(found is not null && found.X >= 420 && found.X <= 480 &&
          found.Y >= 110 && found.Y <= 150 &&
          found.Right > 1300 && found.Bottom > 700,
        "v72 canvas found despite coloured blobs, panel excluded");
    // A coloured band covering the full canvas width for a
    // short height does not split the canvas in two.
    var banded = Scene();
    for (var y = 90; y < 102; y++)
        for (var x = 110; x < W; x++)
            banded[y * W + x] = new DrawCanvas.Rgb(237, 28, 36);
    var bandFound = DrawCanvas.FindWhiteCanvas(
        banded, W, H, step: 4);
    Check(bandFound is not null && bandFound.Y <= 140 &&
          bandFound.Bottom > 700 && bandFound.X >= 420,
        "v72 full-width blob band does not split canvas");
    // No canvas at all: grey/dark screen, small white buttons.
    var none = Enumerable.Repeat(
        new DrawCanvas.Rgb(90, 90, 95), W * H).ToList();
    for (var y = 40; y < 60; y++)
        for (var x = 40; x < 90; x++)
            none[y * W + x] = new DrawCanvas.Rgb(255, 255, 255);
    Check(DrawCanvas.FindWhiteCanvas(none, W, H, step: 4) is null,
        "v72 no white canvas returns null (honest fail path)");
    // Canvas almost fully painted over: only a narrow white
    // strip remains, below the size floor -> null, no guessing.
    var covered = Scene();
    for (var y = 30; y < H; y++)
        for (var x = 110; x < W; x++)
            if (x < 200 || x >= 230)
                covered[y * W + x] =
                    new DrawCanvas.Rgb(237, 28, 36);
    Check(DrawCanvas.FindWhiteCanvas(covered, W, H, step: 4)
            is null,
        "v72 mostly-covered canvas rejected, not guessed");
}

// ---- v74 drag stroke: injected held moves, probe evidence ----
// Live v73: pencil thickness 6, drags inside canvas, no new
// lines. Root: DragPath moved via SetCursorPos teleports
// between SendInput down/up; Paint 3D got no held-move input.
{
    var plan = DragStroke.Plan(new[] { (500, 300), (700, 300) },
        delayMs: 7);
    Check(plan.Count > 40 &&
          plan[0].Kind == DragStroke.Kind.Move &&
          plan[1].Kind == DragStroke.Kind.Down &&
          plan[^1].Kind == DragStroke.Kind.Up &&
          plan.Count(e => e.Kind == DragStroke.Kind.Down) == 1 &&
          plan.Count(e => e.Kind == DragStroke.Kind.Up) == 1,
        "v74 plan is move, one down, held moves, one up");
    Check(plan[0].DelayAfterMs >= 60 &&
          plan[1].DelayAfterMs >= 90 &&
          plan[^2].DelayAfterMs >= 60,
        "v74 settle before down, hold after down, settle before up");
    var maxStep = 0.0;
    for (var i = 1; i + 1 < plan.Count; i++)
        maxStep = Math.Max(maxStep, Math.Sqrt(
            (plan[i + 1].X - plan[i].X) * (plan[i + 1].X - plan[i].X) +
            (plan[i + 1].Y - plan[i].Y) * (plan[i + 1].Y - plan[i].Y)));
    Check(maxStep <= DragStroke.MaxStepPx + 1 &&
          plan[^1].X == 700 && plan[^1].Y == 300,
        "v74 held moves densified to <=4px, exact endpoint");
    Check(plan.All(e => (e.Flags & DragStroke.FlagMove) != 0 &&
              (e.Flags & DragStroke.FlagAbsolute) != 0 &&
              (e.Flags & DragStroke.FlagVirtualDesk) != 0) &&
          (plan[1].Flags & DragStroke.FlagLeftDown) != 0 &&
          (plan[^1].Flags & DragStroke.FlagLeftUp) != 0,
        "v74 every event MOVE|ABSOLUTE|VIRTUALDESK, down/up flags");
    Check(DragStroke.Plan(new[] { (10, 10) }).Count == 0 &&
          DragStroke.Plan(new[] { (10, 10), (10, 10) }).Count == 0,
        "v74 degenerate drag plans nothing");
    Check(DragStroke.NormalizeAbsolute(0, 0, 1366) == 0 &&
          DragStroke.NormalizeAbsolute(1365, 0, 1366) == 65535 &&
          Math.Abs(DragStroke.NormalizeAbsolute(683, 0, 1366) -
              32768) <= 32 &&
          DragStroke.NormalizeAbsolute(-50, 0, 1366) == 0 &&
          DragStroke.NormalizeAbsolute(9999, 0, 1366) == 65535,
        "v74 absolute coords normalized and clamped");
    // Segment evidence: drawn line passes; unchanged, old blob
    // elsewhere, and a single dot all fail.
    const int W = 400, H = 300;
    List<DrawCanvas.Rgb> Blank() => Enumerable.Repeat(
        new DrawCanvas.Rgb(255, 255, 255), W * H).ToList();
    var before = Blank();
    var drawn = Blank();
    for (var x = 100; x <= 260; x++)
        for (var y = 148; y <= 152; y++)
            drawn[y * W + x] = new DrawCanvas.Rgb(10, 10, 10);
    var evDrawn = DragStroke.AnalyzeSegment(before, drawn,
        W, H, 1, (100, 150), (260, 150), "black");
    Check(evDrawn.Verified && evDrawn.Coverage >= 0.9,
        "v74 probe line verified by pixels along segment");
    var evNone = DragStroke.AnalyzeSegment(before, Blank(),
        W, H, 1, (100, 150), (260, 150), "black");
    Check(!evNone.Verified && evNone.Changed == 0,
        "v74 unchanged canvas fails probe (v73 live shape)");
    var blob = Blank();
    for (var y = 20; y < 80; y++)
        for (var x = 20; x < 80; x++)
            blob[y * W + x] = new DrawCanvas.Rgb(10, 10, 10);
    Check(!DragStroke.AnalyzeSegment(before, blob, W, H, 1,
              (100, 150), (260, 150), "black").Verified,
        "v74 old blob elsewhere does not verify probe");
    var dot = Blank();
    for (var y = 146; y <= 154; y++)
        for (var x = 96; x <= 104; x++)
            dot[y * W + x] = new DrawCanvas.Rgb(10, 10, 10);
    Check(!DragStroke.AnalyzeSegment(before, dot, W, H, 1,
              (100, 150), (260, 150), "black").Verified,
        "v74 single press dot does not verify probe");
}

// ---- v75 blue door: select نيلي/dark blue, count cyan-blue ----
// Live house was visible (black body, red roof, cyan door) but
// door verification failed and the blue count decreased: the
// swatch path could settle for أزرق مائي and the pixel test
// missed part of the cyan/dark-blue family actually drawn.
{
    var houseAr = new DrawTaskState(
        "افتح الرسام وارسم بيت بسقف أحمر وباب أزرق");
    var houseEn = new DrawTaskState(
        "draw a house with a red roof and a blue door");
    Check(houseAr.Parts[2].Color == "blue" &&
          houseAr.Parts[2].ColorLabel == "نيلي" &&
          houseEn.Parts[2].ColorLabel == "dark blue" &&
          DrawTaskState.CanonicalColorForLabel("نيلي") == "blue" &&
          DrawTaskState.CanonicalColorForLabel("Dark Blue") == "blue" &&
          DrawTaskState.CanonicalColorForLabel("أزرق") == "blue",
        "v75 blue part labels prefer نيلي/dark blue");

    // Preference beats palette order/position: aqua first and
    // plain blue second still lose to نيلي; same in English.
    var paletteAr = new List<BbElement>
    {
        new("أزرق مائي", "Button", X: 100, Y: 100,
            Width: 36, Height: 36),
        new("أزرق", "Button", X: 150, Y: 100,
            Width: 36, Height: 36),
        new("نيلي", "Button", X: 200, Y: 100,
            Width: 36, Height: 36),
    };
    var paletteEn = new List<BbElement>
    {
        new("Aqua", "Button", X: 100, Y: 100,
            Width: 36, Height: 36),
        new("Blue", "Button", X: 150, Y: 100,
            Width: 36, Height: 36),
        new("Dark Blue", "Button", X: 200, Y: 100,
            Width: 36, Height: 36),
    };
    Check(DrawTaskState.FindColorElement(paletteAr, "blue",
              1366, 768)?.Name == "نيلي" &&
          DrawTaskState.FindColorElement(paletteEn, "blue",
              1366, 768)?.Name == "Dark Blue",
        "v75 نيلي/dark blue swatch beats plain blue and aqua");
    // Fallbacks stay available, in order, and a disabled dark
    // swatch or a large preview never wins over a real swatch.
    Check(DrawTaskState.FindColorElement(
              paletteAr.Take(2).ToList(), "blue", 1366, 768)
              ?.Name == "أزرق" &&
          DrawTaskState.FindColorElement(
              paletteAr.Take(1).ToList(), "blue", 1366, 768)
              ?.Name == "أزرق مائي" &&
          DrawTaskState.FindColorElement(new List<BbElement>
          {
              new("نيلي", "Button", Enabled: false, X: 100,
                  Y: 100, Width: 36, Height: 36),
              new("أزرق مائي", "Button", X: 150, Y: 100,
                  Width: 36, Height: 36),
          }, "blue", 1366, 768)?.Name == "أزرق مائي" &&
          DrawTaskState.FindColorElement(new List<BbElement>
          {
              new("نيلي", "Text", X: 100, Y: 100,
                  Width: 220, Height: 80),
              new("أزرق مائي", "Button", X: 150, Y: 220,
                  Width: 36, Height: 36),
          }, "blue", 1366, 768)?.Name == "أزرق مائي",
        "v75 blue fallback plain then aqua, disabled/preview lose");

    // Whole cyan-blue family counts: dark navy/indigo, pure
    // blue, aqua, cyan, pale blue. Neighbours do not.
    Check(DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(0, 32, 96)) &&
          DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(63, 72, 204)) &&
          DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(0, 0, 255)) &&
          DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(0, 174, 239)) &&
          DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(0, 255, 255)) &&
          DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(173, 216, 230)) &&
          !DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(0, 200, 80)) &&
          !DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(120, 120, 125)) &&
          !DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(255, 255, 255)) &&
          !DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(237, 28, 36)) &&
          !DrawCanvas.IsColorPixel("blue",
              new DrawCanvas.Rgb(128, 0, 128)),
        "v75 cyan-blue family pixels count, green/grey/white do not");

    // Count-decrease shape: old pure-blue pixels partly covered
    // by body/roof, new door laid down cyan. Family counting
    // sees the door, so after > baseline instead of falling.
    const int CW = 100, CH = 100;
    List<DrawCanvas.Rgb> Scene(int pure, int cyan)
    {
        var px = Enumerable.Repeat(
            new DrawCanvas.Rgb(255, 255, 255), CW * CH).ToList();
        for (var i = 0; i < pure; i++)
            px[i] = new DrawCanvas.Rgb(0, 0, 255);
        for (var i = 0; i < cyan; i++)
            px[pure + i] = new DrawCanvas.Rgb(0, 220, 235);
        return px;
    }
    var region = new DrawCanvas.Rect(0, 0, CW, CH);
    var baseBlue = DrawCanvas.CountColor(
        Scene(200, 0), CW, CH, region, "blue");
    var afterBlue = DrawCanvas.CountColor(
        Scene(100, 300), CW, CH, region, "blue");
    Check(baseBlue == 200 && afterBlue == 400 &&
          DrawCanvas.ColorsVerified(
              new Dictionary<string, int> { ["blue"] = baseBlue },
              new Dictionary<string, int> { ["blue"] = afterBlue },
              new[] { "blue" }),
        "v75 cyan door raises blue count instead of decreasing");

    // Shape evidence accepts a cyan door outline on the house
    // geometry (the visible live door), not only pure blue.
    const int W = 683, H = 384, Step = 2;
    var geom = DrawCanvas.HouseGeometry(
        new DrawCanvas.Rect(440, 120, 900, 620));
    var door = geom.First(g => g.Name == "door");
    var px = Enumerable.Repeat(
        new DrawCanvas.Rgb(255, 255, 255), W * H).ToList();
    foreach (var q in DrawCanvas.ShapePoints(door))
        for (var y = Math.Max(0, q.Y / Step - 2);
             y <= Math.Min(H - 1, q.Y / Step + 2); y++)
            for (var x = Math.Max(0, q.X / Step - 2);
                 x <= Math.Min(W - 1, q.X / Step + 2); x++)
                px[y * W + x] = new DrawCanvas.Rgb(0, 220, 235);
    var evOutline = DrawCanvas.AnalyzeShape(px, W, H, Step, door, "blue");
    for (var y = door.Box.Y / Step; y <= door.Box.Bottom / Step; y++)
        for (var x = door.Box.X / Step; x <= door.Box.Right / Step; x++)
            if (x >= 0 && x < W && y >= 0 && y < H)
                px[y * W + x] = new DrawCanvas.Rgb(0, 220, 235);
    var ev = DrawCanvas.AnalyzeShape(px, W, H, Step, door, "blue");
    Check(evOutline.Coverage > 0.8 && !evOutline.FillOk && ev.Verified && ev.Coverage > 0.8,
        "v75 cyan door outline verified by shape evidence");
}

// ---- v76: complete multi-part rocket design ----
{
    Check(BlockbenchRocket.IsDesignRequest(
            "افتح Blockbench وصمم صاروخ كامل") &&
        BlockbenchRocket.IsDesignRequest(
            "design a complete rocket in Blockbench") &&
        BlockbenchRocket.IsDesignRequest("سوي صاروخ في بلوك بانش") &&
        BlockbenchRocket.IsDesignRequest(
            "ابني صاروخ بأجزاء في Blockbench"),
        "v76 rocket design requests parse ar/en");
    Check(!BlockbenchRocket.IsDesignRequest(
            "ابحث في جوجل عن صاروخ") &&
        !BlockbenchRocket.IsDesignRequest(
            "search google for rocket design") &&
        !BlockbenchRocket.IsDesignRequest("افتح صاروخ") &&
        !BlockbenchRocket.IsDesignRequest(
            "افتح Blockbench وسوي مشروع جديد وزيد مكعب وسميه rocket وكبره"),
        "v76 search/mention/single-cube rename are not designs");
    var bbRocket = new BlockbenchTaskState(
        "افتح Blockbench وصمم صاروخ كامل");
    Check(bbRocket.IsEdit && bbRocket.IsRocketDesign &&
        !bbRocket.RenameAsked && !bbRocket.ResizeAsked &&
        bbRocket.PromptNote().Contains("BLOCKBENCH_ROCKET"),
        "v76 rocket state is edit, not rename/resize");
    var bbSingle = new BlockbenchTaskState(
        "افتح Blockbench وزيد مكعب وسميه rocket وكبره");
    Check(bbSingle.IsEdit && !bbSingle.IsRocketDesign &&
        bbSingle.TargetName == "rocket",
        "v76 single cube rocket stays on v57 path");

    var parts = BlockbenchRocket.Parts;
    Check(parts.Count == 5 &&
        parts.Select(p => p.Name).SequenceEqual(new[] {
            "rocket body", "rocket nose", "rocket fin left",
            "rocket fin right", "rocket window" }) &&
        parts.All(p => p.Size.Count == 3 &&
            p.Position.Count == 3 && p.Size.All(v => v > 0)),
        "v76 five named parts with size+position");
    var body = parts[0]; var nose = parts[1];
    var finL = parts[2]; var finR = parts[3]; var win = parts[4];
    Check(nose.Position[1] == body.Position[1] + body.Size[1] &&
        finL.Position[0] + finL.Size[0] == body.Position[0] &&
        finR.Position[0] == body.Position[0] + body.Size[0] &&
        finL.Size.SequenceEqual(finR.Size) &&
        win.Position[2] == body.Position[2] + body.Size[2] &&
        win.Position[1] > body.Position[1] &&
        win.Position[1] + win.Size[1] <
            body.Position[1] + body.Size[1],
        "v76 geometry: nose on body, fins touch sides, window front");

    // Outliner rows: glyph-joined names, distinct rows.
    var rows = new List<BbElement> {
        new("Outliner", "Text", X: 10, Y: 520, Width: 80, Height: 16),
    };
    for (var i = 0; i < parts.Count; i++)
        rows.Add(new BbElement(
            "\uF1FC" + parts[i].Name + "\uF1FCvisibility",
            "ListItem", Id: 100 + i,
            X: 20, Y: 545 + i * 28, Width: 220, Height: 22));
    Check(BlockbenchRocket.NamesVerified(rows, 1366, 768) &&
        BlockbenchRocket.MissingParts(rows, 1366, 768).Count == 0 &&
        BlockbenchRocket.FindPartRow(rows, "rocket nose",
            1366, 768)?.Id == 101,
        "v76 all five glyph rows verified distinct");
    var partial = rows.Take(4).ToList();
    Check(!BlockbenchRocket.NamesVerified(partial, 1366, 768) &&
        BlockbenchRocket.MissingParts(partial, 1366, 768)
            .Select(p => p.Name).SequenceEqual(new[] {
                "rocket fin right", "rocket window" }) &&
        bbRocket.Missing(partial, null, 1366, 768)
            .Contains("rocket window"),
        "v76 missing parts named honestly");
    var meshRow = new List<BbElement>(rows) {
        new("mesh rocket window", "ListItem", Id: 200,
            X: 20, Y: 545, Width: 220, Height: 22),
    };
    meshRow.RemoveAt(5);
    Check(!BlockbenchRocket.NamesVerified(meshRow, 1366, 768),
        "v76 mesh row named like a part never verifies");
    Check(!bbRocket.Verified(rows, null, 1366, 768),
        "v76 names alone never verify (transform per part)");

    Check(BlockbenchRocket.TransformVerified(body,
            new double[] { 8, 16, 8 },
            new double[] { -4, 4, -4 }) &&
        !BlockbenchRocket.TransformVerified(body,
            new double[] { 8, 2, 8 },
            new double[] { -4, 4, -4 }) &&
        !BlockbenchRocket.TransformVerified(body,
            new double[] { 8, 16, 8 },
            new double[] { -4, 4, 0 }),
        "v76 transform exact; partial size/pos rejected");

    // TRANSFORM panel: Position row above Size row, stacked
    // close; each finder returns only its own row.
    var panel = new List<BbElement> {
        new("TRANSFORM", "Text", X: 1060, Y: 113, Width: 90, Height: 20),
        new("ELEMENT", "Text", X: 1170, Y: 113, Width: 80, Height: 20),
        new("Position", "Text", X: 1060, Y: 145, Width: 60, Height: 16),
        new("-4", "Group", X: 1130, Y: 143, Width: 36, Height: 20),
        new("4", "Group", X: 1175, Y: 143, Width: 36, Height: 20),
        new("-4", "Group", X: 1220, Y: 143, Width: 36, Height: 20),
        new("Size", "Text", X: 1060, Y: 180, Width: 40, Height: 16),
        new("8", "Group", X: 1130, Y: 178, Width: 36, Height: 20),
        new("16", "Group", X: 1175, Y: 178, Width: 36, Height: 20),
        new("8", "Group", X: 1220, Y: 178, Width: 36, Height: 20),
    };
    Check(BlockbenchWorkflow.TransformFieldValues(
            BlockbenchWorkflow.FindPositionFields(panel, 1366, 768))
            .SequenceEqual(new double[] { -4, 4, -4 }) &&
        BlockbenchWorkflow.TransformFieldValues(
            BlockbenchWorkflow.FindStrictSizeFields(panel, 1366, 768))
            .SequenceEqual(new double[] { 8, 16, 8 }),
        "v76 position/size rows never mixed");

    // Model-fallback gates.
    Check(bbRocket.Validate(
            new DesktopAction("press", Keys: "ctrl+a"), rows)
            ?.Contains("blockbench_rocket") == true &&
        bbRocket.Validate(
            new DesktopAction("type", Label: "Document",
                Text: "rocket body"), rows)
            ?.Contains("blockbench_rocket") == true &&
        bbRocket.Validate(
            new DesktopAction("type", Label: "name",
                Text: "rocket body"), rows) is null &&
        bbRocket.Validate(
            new DesktopAction("type", Label: "canvas",
                Text: "16"), rows)
            ?.Contains("blockbench_rocket") == true &&
        bbRocket.Validate(
            new DesktopAction("type", Label: "position",
                Text: "-4"), rows) is null,
        "v76 gates: ctrl+a, part name field, numeric field");
}


// ---- v77 general app knowledge ----
{
    var reg = new AppToolRegistry();
    var word = new List<BbElement> {
        new("Home", "TabItem", Id: 1, X: 10, Y: 10, Width: 60, Height: 24),
        new("Insert", "TabItem", Id: 2, X: 80, Y: 10, Width: 60, Height: 24),
        new("Bold", "Button", Id: 3, X: 10, Y: 50, Width: 30, Height: 30),
        new("Font Colour", "SplitButton", Id: 4, X: 50, Y: 50, Width: 40, Height: 30),
        new("Delete", "Button", Id: 5, X: 100, Y: 50, Width: 40, Height: 30),
        new("", "Button", Id: 6, X: 0, Y: 0, Width: 10, Height: 10),
        new("Page 1 content", "Document", Id: 7, X: 0, Y: 100, Width: 800, Height: 500),
    };
    Check(reg.Observe("WINWORD", word) == 5 &&
        reg.Count("winword") == 5 &&
        reg.Observe("WINWORD", word) == 0,
        "v77 catalog learned live from UIA, cached per app");
    Check(reg.FindExact("WINWORD", "bold")?.Id == 3 &&
        reg.FindExact("WINWORD", "Font") is null,
        "v77 exact tool lookup, no partial guess");
    var catalog = reg.PromptCatalog("WINWORD",
        "make it bold and change font colour");
    Check(catalog.Contains("\"Bold\"") &&
        catalog.Contains("APP TOOL CATALOG"),
        "v77 prompt catalog carries exact tool names");
    Check(!catalog.Contains("id=") && !catalog.Contains("@"),
        "catalog carries no stale ids or pixel positions");
    Check(ActionGates.ScrollsDown(new DesktopAction("scroll", Text: "down", Y: 100)) &&
        !ActionGates.ScrollsDown(new DesktopAction("scroll", Text: "up", Y: 900)) &&
        ActionGates.ScrollsDown(new DesktopAction("scroll", Y: 900)),
        "scroll direction comes from text, y only as fallback");
    var targets = reg.ExplorationTargets("WINWORD");
    Check(targets.All(t => t.Role == "TabItem") &&
        targets.All(t => !t.IsDangerous) &&
        reg.MarkExplored("WINWORD", targets[0]) &&
        !reg.MarkExplored("WINWORD", targets[0]),
        "v77 exploration menus/tabs only, once each");
    Check(new UiTool("Delete", "Button", "", 5, 0, 0, 40, 30, true)
            .IsDangerous &&
        !new UiTool("Bold", "Button", "", 3, 0, 0, 30, 30, true)
            .IsDangerous,
        "v77 dangerous tools never explored");
    var alts = reg.Alternatives("WINWORD", "Font Size");
    Check(alts.Any(a => a.Name == "Font Colour"),
        "v77 alternative tool for failed click");
    var before = new List<BbElement> {
        new("Bold", "Button", Id: 3, X: 0, Y: 0, Width: 30, Height: 30) };
    var after = new List<BbElement>(before) {
        new("Table", "Button", Id: 9, X: 0, Y: 40, Width: 30, Height: 30) };
    Check(AppKnowledge.VerifyEffect("Doc", before, "Doc", after)
            .Verified &&
        !AppKnowledge.VerifyEffect("Doc", before, "Doc", before)
            .Verified,
        "v77 effect verify: revealed tool vs no effect");
    Check(AppKnowledge.WantsCleanCanvas(
            "افتح الرسام وارسم بيت بسقف أحمر") &&
        !AppKnowledge.WantsCleanCanvas("عدل الرسمة وغير لون السقف") &&
        AppKnowledge.FindDiscardChoice(new List<BbElement> {
            new("Save", "Button", Id: 1, X: 0, Y: 0, Width: 80, Height: 30),
            new("Don't Save", "Button", Id: 2, X: 90, Y: 0, Width: 80, Height: 30),
        })?.Id == 2,
        "v77 clean canvas for new drawing, discard choice found");
    var tree = new DrawTaskState("ارسم شجرة بجذع بني وأوراق خضراء");
    var boat = new DrawTaskState("draw a boat with a red sail");
    Check(tree.IsTemplate && tree.Parts.Count == 2 &&
        boat.IsTemplate && boat.Parts.Count == 3,
        "v77 generalized drawing templates parse");
    var canvas = new DrawCanvas.Rect(600, 200, 400, 400);
    var geom = DrawCanvas.GenericGeometry(canvas, boat.Parts);
    Check(geom.Count == 3 && geom.All(g =>
            g.Box.X >= canvas.X && g.Box.Y >= canvas.Y &&
            g.Box.Right <= canvas.Right &&
            g.Box.Bottom <= canvas.Bottom),
        "v77 generic geometry inside canvas");
}


// ---- v78 target-first, clean canvas, tree colours ----
{
    Check(AppKnowledge.TargetApp(
            "افتح الرسام وارسم شجرة") == "الرسام" &&
        AppKnowledge.TargetApp(
            "افتح Visual Studio Code وسوي مشروع") ==
            "visual studio code" &&
        AppKnowledge.TargetApp("ارسم شجرة") == "" &&
        AppKnowledge.TargetApp("افتح مجلد التنزيلات") == "",
        "v78 target app parsed from open clause");
    Check(!AppKnowledge.IsForegroundTarget("الرسام",
            "dad.schem - Visual Studio Code", "Code") &&
        AppKnowledge.IsForegroundTarget("الرسام",
            "بدون عنوان - الرسام ثلاثي الأبعاد",
            "PaintStudio") &&
        AppKnowledge.IsForegroundTarget("", "anything", "x"),
        "v78 exploration only in foreground target");
    Check(AppKnowledge.FindDiscardChoice(new List<BbElement> {
            new("حفظ", "Button", Id: 1, X: 0, Y: 0, Width: 80, Height: 30),
            new("عدم الحفظ", "Button", Id: 2, X: 90, Y: 0, Width: 80, Height: 30),
        })?.Id == 2 &&
        AppKnowledge.FindMenuButton(new List<BbElement> {
            new("قائمة", "Button", Id: 3, X: 0, Y: 0, Width: 40, Height: 30),
        })?.Id == 3 &&
        AppKnowledge.FindNewChoice(new List<BbElement> {
            new("New window", "MenuItem", Id: 4, X: 0, Y: 0, Width: 90, Height: 30),
            new("جديد", "MenuItem", Id: 5, X: 0, Y: 40, Width: 90, Height: 30),
        })?.Id == 5,
        "v78 discard/menu/new choices for clean canvas");
    // Blank vs old drawing by white ratio inside canvas.
    var pix = new List<DrawCanvas.Rgb>();
    for (var y = 0; y < 100; y++)
        for (var x = 0; x < 100; x++)
            pix.Add(new DrawCanvas.Rgb(255, 255, 255));
    var rect = new DrawCanvas.Rect(0, 0, 400, 400);
    var blankRatio = DrawCanvas.WhiteRatio(pix, 100, 100, rect);
    for (var i = 0; i < pix.Count / 4; i++)
        pix[i] = new DrawCanvas.Rgb(200, 30, 30);
    var dirtyRatio = DrawCanvas.WhiteRatio(pix, 100, 100, rect);
    Check(DrawCanvas.IsBlankCanvas(blankRatio) &&
        !DrawCanvas.IsBlankCanvas(dirtyRatio),
        "v78 blank canvas verified by white ratio");
    var treeDefault = new DrawTaskState("ارسم شجرة");
    var treeSwapped = new DrawTaskState("ارسم شجرة خضراء وبنية");
    var treeExplicit = new DrawTaskState(
        "ارسم شجرة بجذع بني وأوراق خضراء");
    Check(treeDefault.Parts[0].Color == "brown" &&
        treeDefault.Parts[1].Color == "green" &&
        treeSwapped.Parts.Count == 2 &&
        treeSwapped.Parts[0].Color == "brown" &&
        treeSwapped.Parts[1].Color == "green" &&
        treeExplicit.Parts[0].Color == "brown" &&
        treeExplicit.Parts[1].Color == "green",
        "v78 tree trunk brown foliage green, never reversed");
    var tgeom = DrawCanvas.GenericGeometry(
        new DrawCanvas.Rect(600, 200, 400, 400),
        treeDefault.Parts);
    Check(tgeom[0].Box.Y > tgeom[1].Box.Y &&
        tgeom[0].Box.Width < tgeom[1].Box.Width,
        "v78 tree geometry trunk below foliage");
}

// ---- v79 blank ratio inside canvas only, grey surround ----
{
    // Live v78: blank canvas measured 0.849 because the
    // detected rect included Paint's grey surround.
    List<DrawCanvas.Rgb> Scene(bool dirty)
    {
        var pix = new List<DrawCanvas.Rgb>();
        for (var y = 0; y < 100; y++)
            for (var x = 0; x < 100; x++)
            {
                var inCanvas = x >= 20 && x < 80 &&
                    y >= 20 && y < 80;
                var stroke = dirty && inCanvas &&
                    x >= 40 && x < 60 && y >= 35 && y < 65;
                pix.Add(stroke
                    ? new DrawCanvas.Rgb(200, 30, 30)
                    : inCanvas
                        ? new DrawCanvas.Rgb(255, 255, 255)
                        : new DrawCanvas.Rgb(170, 170, 170));
            }
        return pix;
    }
    var rect = new DrawCanvas.Rect(0, 0, 400, 400);
    var blank = DrawCanvas.WhiteRatio(Scene(false), 100, 100,
        rect);
    var dirty = DrawCanvas.WhiteRatio(Scene(true), 100, 100,
        rect);
    Check(DrawCanvas.IsBlankCanvas(blank),
        $"v79 grey surround trimmed, blank={blank:F3}");
    Check(!DrawCanvas.IsBlankCanvas(dirty),
        $"v79 interior strokes still dirty={dirty:F3}");
    // Saturated edge (old drawing to the canvas edge) is
    // never trimmed away into a false blank.
    var edge = Scene(false);
    for (var i = 0; i < edge.Count / 4; i++)
        edge[i] = new DrawCanvas.Rgb(30, 160, 30);
    Check(!DrawCanvas.IsBlankCanvas(
            DrawCanvas.WhiteRatio(edge, 100, 100, rect)),
        "v79 coloured edge not trimmed to blank");
}

// ---- v80 largest white component, sidebar excluded ----
{
    // Live v79: rect 28,248,1220x372 included the sidebar,
    // blank canvas white_ratio=0.858. Scene: white sidebar
    // buttons x<260px, grey surround, white canvas right.
    const int W = 342, H = 192; // 1366x768 sampled /4
    List<DrawCanvas.Rgb> Scene(bool dirty)
    {
        var pix = new List<DrawCanvas.Rgb>();
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var sidebarWhite = x < 60 && y >= 60 && y < 160;
                var canvas = x >= 95 && x < 310 &&
                    y >= 62 && y < 155;
                var stroke = dirty && canvas &&
                    x >= 150 && x < 250 && y >= 85 && y < 135;
                pix.Add(stroke
                    ? new DrawCanvas.Rgb(200, 30, 30)
                    : sidebarWhite || canvas
                        ? new DrawCanvas.Rgb(255, 255, 255)
                        : new DrawCanvas.Rgb(170, 170, 170));
            }
        return pix;
    }
    var (rect, ratio) = DrawCanvas.LargestWhiteComponent(
        Scene(false), W, H, step: 4);
    Check(rect is not null && rect.X >= 260 &&
          DrawCanvas.IsBlankCanvas(ratio),
        $"v80 blank component right of sidebar ratio={ratio:F3}");
    var (drect, dratio) = DrawCanvas.LargestWhiteComponent(
        Scene(true), W, H, step: 4);
    Check(drect is not null && drect.X >= 260 &&
          !DrawCanvas.IsBlankCanvas(dratio),
        $"v80 old strokes inside bbox dirty={dratio:F3}");
}

// ---- v81 light brown + no System-menu exploration ----
{
    Check(DrawCanvas.IsColorPixel("brown",
            new DrawCanvas.Rgb(210, 170, 140)) &&
          DrawCanvas.IsColorPixel("brown",
            new DrawCanvas.Rgb(165, 115, 80)) &&
          DrawCanvas.IsColorPixel("brown",
            new DrawCanvas.Rgb(120, 75, 45)) &&
          !DrawCanvas.IsColorPixel("brown",
            new DrawCanvas.Rgb(255, 140, 40)) &&
          !DrawCanvas.IsColorPixel("brown",
            new DrawCanvas.Rgb(245, 180, 200)) &&
          !DrawCanvas.IsColorPixel("brown",
            new DrawCanvas.Rgb(200, 200, 200)),
        "v81 light tan trunk counts as brown");
    var reg = new AppToolRegistry();
    reg.Observe("Paint", new List<BbElement> {
        new("System", "MenuItem", Id: 1, X: 0, Y: 0, Width: 30, Height: 20),
        new("النظام", "MenuItem", Id: 2, X: 0, Y: 0, Width: 30, Height: 20),
        new("Brushes", "TabItem", Id: 3, X: 100, Y: 0, Width: 60, Height: 20),
    });
    var targets = reg.ExplorationTargets("Paint");
    Check(targets.Count == 1 && targets[0].Name == "Brushes",
        "v81 System/window menu never explored");
}

// ---- v82 clean before first model round, no drag before clean ----
{
    var house = "افتح الرسام وارسم بيت بسقف أحمر وباب أزرق";
    Check(AppKnowledge.CleanCanvasPending(house, false) &&
          !AppKnowledge.CleanCanvasPending(house, true) &&
          !AppKnowledge.CleanCanvasPending(
              "عدل الرسمة وغير لون السقف", false),
        "v82 clean pending only for new drawing, until verified");
    Check(!AppKnowledge.ModelActionAllowedBeforeClean(
              house, false, "drag") &&
          !AppKnowledge.ModelActionAllowedBeforeClean(
              house, false, " Drag ") &&
          AppKnowledge.ModelActionAllowedBeforeClean(
              house, false, "open") &&
          AppKnowledge.ModelActionAllowedBeforeClean(
              house, false, "click") &&
          AppKnowledge.ModelActionAllowedBeforeClean(
              house, true, "drag") &&
          AppKnowledge.ModelActionAllowedBeforeClean(
              "عدل الرسمة وغير لون السقف", false, "drag"),
        "v82 no model drag before clean verified; open allowed");
}

// ---- v83 focus Paint + top-right قائمة > جديد ----
{
    // Live v82: Ctrl+N no dialog, ratio stuck 0.973,
    // menu=none. Focus title bar first; menu geometry
    // fallback top-right; rightmost exact قائمة wins over
    // left توسعة القائمة.
    var (tx, ty) = AppKnowledge.PaintTitleBarPoint(1366, 768);
    var (mx, my) = AppKnowledge.PaintMenuPoint(1366, 768);
    Check(tx == 683 && ty < 32 && mx > 1300 && my < 80,
        "v83 title-bar focus point + top-right menu point");
    Check(AppKnowledge.FindMenuButton(new List<BbElement> {
            new("توسيع القائمة", "Button", Id: 1, X: 10, Y: 40, Width: 40, Height: 30),
            new("قائمة", "Button", Id: 2, X: 1310, Y: 30, Width: 44, Height: 36),
            new("File", "MenuItem", Id: 3, X: 60, Y: 40, Width: 40, Height: 30),
        })?.Id == 2 &&
        AppKnowledge.FindMenuButton(new List<BbElement> {
            new("توسيع القائمة", "Button", Id: 1, X: 10, Y: 40, Width: 40, Height: 30),
        }) is null,
        "v83 rightmost قائمة, expand-panel never menu");
    Check(AppKnowledge.FindNewChoice(new List<BbElement> {
            new("فتح", "MenuItem", Id: 1, X: 1200, Y: 80, Width: 120, Height: 36),
            new("جديد", "MenuItem", Id: 2, X: 1200, Y: 120, Width: 120, Height: 36),
        })?.Id == 2,
        "v83 جديد found inside قائمة menu");
}


// ---- v84 drawing quality: filled tree, aspect, fill verify ----
{
    var tree = new DrawTaskState("ارسم شجرة خضراء");
    var geom = DrawCanvas.GenericGeometry(
        new DrawCanvas.Rect(384, 248, 864, 372), tree.Parts);
    var trunk = geom.First(g => g.Name == "trunk");
    var foliage = geom.First(g => g.Name == "foliage");
    Check(foliage.Box.Width == foliage.Box.Height &&
          trunk.Box.Width <= foliage.Box.Width / 4 &&
          trunk.Box.Y > foliage.Box.Y,
        "v84 foliage square (not wide oval), trunk narrow");
    var fStrokes = DrawCanvas.ShapeStrokes(foliage);
    var tStrokes = DrawCanvas.ShapeStrokes(trunk);
    Check(fStrokes.Count == 6 && tStrokes.Count == 4,
        "v84 foliage 3 filled circles, trunk fill+2 branches");
    // Aspect in every template: circles square on wide canvas.
    var sun = new DrawTaskState("ارسم شمس صفراء");
    var car = new DrawTaskState("ارسم سيارة حمراء");
    Check(DrawCanvas.GenericGeometry(
            new DrawCanvas.Rect(0, 0, 900, 300), sun.Parts)
            .Where(g => g.Shape == "circle")
            .All(g => g.Box.Width == g.Box.Height) &&
        DrawCanvas.GenericGeometry(
            new DrawCanvas.Rect(0, 0, 900, 300), car.Parts)
            .Where(g => g.Shape == "circle")
            .All(g => g.Box.Width == g.Box.Height),
        "v84 circle aspect preserved in all templates");
    // Filled vs outline-only by fill ratio.
    const int W = 683, H = 384, Step = 2;
    var px = Enumerable.Repeat(new DrawCanvas.Rgb(255, 255, 255),
        W * H).ToList();
    var green = new DrawCanvas.Rgb(20, 180, 40);
    foreach (var stroke in fStrokes)
        foreach (var q in stroke)
            for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                {
                    var x = q.X / Step + dx;
                    var y = q.Y / Step + dy;
                    if (x >= 0 && x < W && y >= 0 && y < H)
                        px[y * W + x] = green;
                }
    var ev = DrawCanvas.AnalyzeShape(px, W, H, Step,
        foliage, "green");
    Check(ev.FillRatio >= 0.20 && ev.Verified,
        $"v84 filled foliage verified fill={ev.FillRatio:F2}");
}


// ---- v85 generic drawing planner + recolour edit ----
{
    var dragonJson = "{\"parts\":[" +
        "{\"name\":\"tail\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.08,0.72],[0.3,0.58],[0.34,0.72],[0.16,0.84]]}," +
        "{\"name\":\"wing\",\"shape\":\"polygon\",\"color\":\"purple\",\"points\":[[0.42,0.48],[0.3,0.12],[0.58,0.18],[0.62,0.44]]}," +
        "{\"name\":\"body\",\"shape\":\"polygon\",\"color\":\"أخضر\",\"points\":[[0.28,0.62],[0.48,0.42],[0.72,0.48],[0.7,0.72],[0.42,0.8]]}," +
        "{\"name\":\"head\",\"shape\":\"circle\",\"color\":\"green\",\"x\":0.72,\"y\":0.28,\"w\":0.2,\"h\":0.3}," +
        "{\"name\":\"bad\",\"shape\":\"blob\",\"color\":\"plaid\",\"x\":2,\"y\":-1,\"w\":0.01,\"h\":0.01}]}";
    var plan = DrawPlanner.Parse(dragonJson);
    Check(plan is { Count: 4 } &&
          plan.Select(x => x.Name).SequenceEqual(
              new[] { "tail", "wing", "body", "head" }) &&
          plan[2].Color == "green",
        "v85 dragon plan parsed body/wings/tail/head, junk dropped");
    Check(DrawPlanner.Parse("not json") is null &&
          DrawPlanner.Parse("{\"parts\":[]}") is null,
        "v85 invalid plan rejected");
    var canvas = new DrawCanvas.Rect(384, 248, 864, 372);
    var geom = DrawPlanner.Geometry(canvas, plan!);
    Check(geom.All(g => g.Box.X >= canvas.X &&
              g.Box.Y >= canvas.Y &&
              g.Box.Right <= canvas.Right + 8 &&
              g.Box.Bottom <= canvas.Bottom + 8) &&
          geom.First(g => g.Name == "head").Box.Width ==
              geom.First(g => g.Name == "head").Box.Height,
        "v85 plan geometry inside canvas, circle squared");
    // Polygon fill + verify (wing purple).
    var wing = geom.First(g => g.Name == "wing");
    var strokes = DrawCanvas.ShapeStrokes(wing);
    const int W = 683, H = 384, Step = 2;
    var px = Enumerable.Repeat(new DrawCanvas.Rgb(255, 255, 255),
        W * H).ToList();
    var purple = new DrawCanvas.Rgb(150, 40, 180);
    foreach (var stroke in strokes)
        foreach (var q in stroke)
            for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                {
                    var x = q.X / Step + dx;
                    var y = q.Y / Step + dy;
                    if (x >= 0 && x < W && y >= 0 && y < H)
                        px[y * W + x] = purple;
                }
    var ev = DrawCanvas.AnalyzeShape(px, W, H, Step, wing, "purple");
    Check(strokes.Count == 2 && ev.FillRatio >= 0.20 && ev.Verified,
        $"v85 polygon wing filled+verified fill={ev.FillRatio:F2}");
    // Stored map + recolour edit (Arabic).
    var map = DrawPlanner.ParseMap(
        DrawPlanner.SerializeMap("تنين", plan!));
    var edit = DrawPlanner.ParseRecolor(
        "غيّر لون الجناح للأزرق", map!);
    Check(edit is { } e && e.Part.Name == "wing" &&
          e.Color == "blue" &&
          DrawPlanner.Recolored(map!, "wing", "blue")
              .First(x => x.Name == "wing").Color == "blue",
        "v85 recolour wing blue from stored map");
    Check(DrawPlanner.ParseRecolor("ارسم تنين أزرق", map!) is null,
        "v85 fresh draw is not a recolour edit");
    Check(new DrawTaskState("ارسم تنين أخضر").IsUnknownSubject &&
          !new DrawTaskState("ارسم شجرة").IsUnknownSubject &&
          DrawPlanner.Fallback("ارسم تنين") is { Count: 5 },
        "v85 unknown subject flagged, dragon fallback ready");
}


// ---- v86 thin old line + full recolour coverage ----
{
    // Thin diagonal green line on white canvas: ratio passes
    // 0.98 but coloured share must call it dirty.
    const int W = 342, H = 192;
    var px = Enumerable.Repeat(new DrawCanvas.Rgb(255,255,255), W*H).ToList();
    var rect = new DrawCanvas.Rect(384, 248, 864, 372);
    var blankColored = DrawCanvas.ColoredShare(px, W, H, rect, step: 4);
    for (var i = 0; i < 80; i++)
        px[(70 + i/2) * W + 110 + i] = new DrawCanvas.Rgb(120, 220, 140);
    var lineColored = DrawCanvas.ColoredShare(px, W, H, rect, step: 4);
    Check(blankColored == 0 && lineColored > 0.0005 &&
          !DrawCanvas.IsBlankCanvas(0.996, lineColored) &&
          DrawCanvas.IsBlankCanvas(0.989, 0) &&
          !DrawCanvas.IsBlankCanvas(0.989),
        $"v86 thin line dirty colored={lineColored:F4}, shadow-only blank");
    // Dense recolour hatch + expanded region cover old red.
    var wing = new DrawCanvas.PartGeometry("wing", "polygon",
        new DrawCanvas.Rect(600, 300, 200, 140),
        new List<(int,int)> { (600,440), (660,300), (800,330), (780,440) });
    var normal = DrawCanvas.ShapeStrokes(wing);
    var dense = DrawCanvas.ShapeStrokes(wing, dense: true);
    var grown = DrawCanvas.Expanded(wing);
    Check(dense.Sum(x => x.Count) > normal.Sum(x => x.Count) * 3 / 2 &&
          grown.Box.X < wing.Box.X && grown.Box.Right > wing.Box.Right &&
          grown.Points!.Min(q => q.X) < wing.Points!.Min(q => q.X),
        "v86 dense hatch + expanded recolour region");
    var redPx = Enumerable.Repeat(new DrawCanvas.Rgb(255,255,255), 683*384).ToList();
    for (var y = 150; y < 220; y++)
        for (var x = 300; x < 400; x++)
            redPx[y*683+x] = new DrawCanvas.Rgb(220, 40, 40);
    Check(DrawCanvas.CountColor(redPx, 683, 384, wing.Box, "red", step: 2) > 40,
        "v86 old red in wing region counted (near-zero gate)");
}

// ---- v87 purple palette, brush switch, compound edit ----
{
    var palette = new List<BbElement>
    {
        new("قرنفلي", "ListItem", X: 114, Y: 648, Width: 36, Height: 36),
        new("وردي", "ListItem", X: 78, Y: 648, Width: 36, Height: 36),
        new("أصفر", "ListItem", X: 114, Y: 612, Width: 36, Height: 36),
    };
    Check(DrawTaskState.ColorLabelFor("purple", arabic: true) == "قرنفلي" &&
          DrawTaskState.CanonicalColorForLabel("بنفسجي") == "purple" &&
          DrawTaskState.CanonicalColorForLabel("قرنفلي") == "purple" &&
          DrawTaskState.FindColorElement(palette, "purple", 1366, 768)
              ?.Name == "قرنفلي",
        "v87 بنفسجي maps to قرنفلي palette swatch");
    var tools = new List<BbElement>
    {
        new("قلم رصاص", "ListItem", X: 200, Y: 200, Width: 40, Height: 40, Selected: true),
        new("فرشاة ألوان زيتية", "ListItem", X: 60, Y: 200, Width: 40, Height: 40),
        new("الفرش", "ListItem", X: 1000, Y: 40, Width: 80, Height: 40),
    };
    Check(DrawCanvas.FindTool(tools, "oil_brush")?.Name ==
              "فرشاة ألوان زيتية" &&
          DrawCanvas.SelectedTool(tools)?.Name == "قلم رصاص" &&
          DrawCanvas.ToolCanonForName("فرشاة ألوان زيتية") == "oil_brush",
        "v87 oil brush found by exact name, selected tool read back");
    var plan = DrawPlanner.Parse(
        "{\"parts\":[" +
        "{\"name\":\"body\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.28,0.62],[0.48,0.42],[0.72,0.48],[0.7,0.72],[0.42,0.8]]}," +
        "{\"name\":\"head\",\"shape\":\"circle\",\"color\":\"green\",\"x\":0.72,\"y\":0.28,\"w\":0.2,\"h\":0.3}," +
        "{\"name\":\"wing\",\"shape\":\"polygon\",\"color\":\"blue\",\"points\":[[0.42,0.48],[0.3,0.12],[0.58,0.18],[0.62,0.44]]}]}")!;
    var steps = DrawPlanner.ParseEdits(
        "غير الجسم لبنفسجي وبدل القلم لفرشاة ألوان زيتية ولون الرأس أصفر",
        plan);
    Check(steps.Count == 3 &&
          steps[0].Kind == "recolor" && steps[0].Part?.Name == "body" &&
          steps[0].Color == "purple" &&
          steps[1].Kind == "tool" && steps[1].Tool == "oil_brush" &&
          steps[2].Kind == "recolor" && steps[2].Part?.Name == "head" &&
          steps[2].Color == "yellow",
        "v87 compound edit body purple, oil brush, head yellow in order");
    var single = DrawPlanner.ParseEdits("غيّر لون الجناح للأزرق", plan);
    Check(single.Count == 1 && single[0].Part?.Name == "wing" &&
          single[0].Color == "blue" &&
          DrawPlanner.ParseEdits("ارسم تنين أزرق", plan).Count == 0,
        "v87 single recolour still works, fresh draw not an edit");
}


// ---- v88 oil-brush yellow head recolour ----
{
    Check(DrawCanvas.IsColorPixel("yellow",
              new DrawCanvas.Rgb(255, 240, 150)) &&
          DrawCanvas.IsColorPixel("yellow",
              new DrawCanvas.Rgb(255, 220, 40)) &&
          !DrawCanvas.IsColorPixel("yellow",
              new DrawCanvas.Rgb(255, 255, 255)) &&
          !DrawCanvas.IsColorPixel("yellow",
              new DrawCanvas.Rgb(210, 170, 140)),
        "v88 pale oil yellow counted, white/brown not yellow");
    Check(DrawCanvas.ToolTargetThickness("oil_brush") == 20 &&
          DrawCanvas.ToolTargetThickness("pencil") == 5 &&
          DrawCanvas.ThicknessOk(new BbElement("السمك", "Slider",
              Value: "20"), 20) &&
          !DrawCanvas.ThicknessOk(new BbElement("السمك", "Slider",
              Value: "5"), 20),
        "v88 oil brush thickness 20, pencil 5, thin oil rejected");
    var head = new DrawCanvas.PartGeometry("head", "circle",
        new DrawCanvas.Rect(900, 300, 110, 110));
    var (pf, pt) = DrawCanvas.ProbeSegment(head);
    Check(pf.Y == 355 && pf.X > 900 && pt.X < 1010 &&
          pt.X - pf.X >= 40,
        "v88 probe inside head centre, not top edge");
    // Pale yellow stroke over green head verifies probe.
    const int W = 683, H = 384;
    var before = Enumerable.Repeat(
        new DrawCanvas.Rgb(60, 180, 60), W * H).ToList();
    var after = before.ToList();
    for (var x = pf.X / 2; x <= pt.X / 2; x++)
        for (var dy = -3; dy <= 3; dy++)
            after[(pf.Y / 2 + dy) * W + x] =
                new DrawCanvas.Rgb(255, 240, 150);
    Check(DragStroke.AnalyzeSegment(before, after, W, H, 2,
              pf, pt, "yellow").Verified &&
          !DragStroke.AnalyzeSegment(before, before, W, H, 2,
              pf, pt, "yellow").Verified,
        "v88 pale yellow on green passes probe, unchanged fails");
    var palette = new List<BbElement>
    {
        new("أصفر فاتح", "ListItem", X: 78, Y: 612,
            Width: 36, Height: 36, Selected: true),
        new("أصفر", "ListItem", X: 114, Y: 612,
            Width: 36, Height: 36),
    };
    Check(DrawTaskState.ExactColorCanon("أصفر فاتح") is null &&
          DrawTaskState.SelectedSwatchCanon(palette) is null &&
          DrawTaskState.FindColorElement(palette, "yellow",
              1366, 768)?.Name == "أصفر",
        "v88 light yellow selected != yellow, exact swatch found");
}

// ---- v89 edit never cleans, preservation, full-size head ----
{
    Check(AppKnowledge.IsEditRequest(
              "غير لون جسم التنين إلى بنفسجي") &&
          AppKnowledge.IsEditRequest(
              "غير القلم إلى فرشاة ألوان زيتية ولون الرأس بالأصفر") &&
          !AppKnowledge.WantsCleanCanvas(
              "عدل الرسمة وارسم جناح أزرق") &&
          !AppKnowledge.WantsCleanCanvas(
              "غير لون الجسم لبنفسجي") &&
          AppKnowledge.WantsCleanCanvas(
              "افتح الرسام وارسم تنين أخضر"),
        "v89 edit never cleans, even with draw word; new draw cleans");
    Check(AppKnowledge.IsCanvasResetAction("press", "ctrl+n", "") &&
          AppKnowledge.IsCanvasResetAction("click", "", "جديد") &&
          AppKnowledge.IsCanvasResetAction("click", "", "عدم الحفظ") &&
          !AppKnowledge.IsCanvasResetAction("click", "", "أصفر") &&
          !AppKnowledge.IsCanvasResetAction("drag", "", ""),
        "v89 canvas-reset model actions identified for stripping");
    var wingBox = new DrawCanvas.Rect(600, 300, 200, 140);
    var headBox = new DrawCanvas.Rect(978, 398, 53, 53);
    Check(DrawCanvas.PartPresent(2000, wingBox) &&
          !DrawCanvas.PartPresent(0, wingBox) &&
          DrawCanvas.PartPresent(600, headBox) &&
          !DrawCanvas.PartPresent(5, headBox),
        "v89 stored part presence: blank canvas fails, dragon passes");
    Check(DrawCanvas.PreservationOk(2000, 1800) &&
          DrawCanvas.PreservationOk(2000, 950) &&
          !DrawCanvas.PreservationOk(2000, 0) &&
          !DrawCanvas.PreservationOk(2000, 400),
        "v89 non-target preservation 45% gate, vanished wing fails");
    var tiny = new DrawCanvas.ShapeEvidence(400, 0.9, 0.8, 0.2, 4, 0.5);
    var full = new DrawCanvas.ShapeEvidence(2400, 0.98, 1.1, 1.2, 4, 0.8);
    Check(!DrawCanvas.FullSizeRecolor(tiny) &&
          DrawCanvas.FullSizeRecolor(full),
        "v89 tiny pill head rejected, full-size head accepted");
}

// ---- v90 blank false-negative: perimeter shadow band ----
{
    // Live: blank after discard white=0.989 colored=0.0099.
    // Full-screen sampled grid, live canvas rect; dark
    // saturated band on the bottom perimeter rows only.
    const int W = 342, H = 192;
    var rect = new DrawCanvas.Rect(384, 248, 864, 372);
    var px = Enumerable.Repeat(new DrawCanvas.Rgb(255,255,255), W*H).ToList();
    for (var y = 152; y < 155; y++)
        for (var x = 96; x < 312; x++)
            px[y * W + x] = new DrawCanvas.Rgb(90, 70, 60);
    var shadow = DrawCanvas.ColoredShare(px, W, H, rect, step: 4);
    Check(shadow <= 0.0005 &&
          DrawCanvas.IsBlankCanvas(0.989, shadow),
        $"v90 perimeter shadow band blank colored={shadow:F4}");
    // Thin diagonal through the core still dirty.
    for (var i = 0; i < 80; i++)
        px[(70 + i / 2) * W + 110 + i] =
            new DrawCanvas.Rgb(120, 220, 140);
    var line = DrawCanvas.ColoredShare(px, W, H, rect, step: 4);
    Check(line > 0.0005 &&
          !DrawCanvas.IsBlankCanvas(0.996, line),
        $"v90 thin core diagonal dirty colored={line:F4}");
    // Small interior blob still dirty.
    var px2 = Enumerable.Repeat(new DrawCanvas.Rgb(255,255,255), W*H).ToList();
    for (var y = 100; y < 112; y++)
        for (var x = 190; x < 206; x++)
            px2[y * W + x] = new DrawCanvas.Rgb(220, 40, 40);
    var blob = DrawCanvas.ColoredShare(px2, W, H, rect, step: 4);
    Check(blob > 0.0005 &&
          !DrawCanvas.IsBlankCanvas(0.99, blob),
        $"v90 interior blob dirty colored={blob:F4}");
}


// ---- v91 early plan save, black eye, latest-plan preserve ----
{
    var json = "{\"parts\":[" +
        "{\"name\":\"left_wing\",\"shape\":\"polygon\",\"color\":\"red\",\"points\":[[0.3,0.5],[0.15,0.15],[0.45,0.2]]}," +
        "{\"name\":\"right_wing\",\"shape\":\"polygon\",\"color\":\"red\",\"points\":[[0.55,0.5],[0.7,0.15],[0.85,0.35]]}," +
        "{\"name\":\"body\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.3,0.6],[0.5,0.45],[0.75,0.55],[0.7,0.75]]}," +
        "{\"name\":\"eye\",\"shape\":\"circle\",\"color\":\"white\",\"x\":0.78,\"y\":0.35,\"w\":0.05,\"h\":0.09}]}";
    var plan = DrawPlanner.Parse(json)!;
    Check(plan.First(x => x.Name == "eye").Color == "black" &&
          DrawPlanner.Prompt("dragon").Contains("never white"),
        "v91 white eye defaults black, prompt forbids white eye");
    // Stored map round-trip keeps latest parts/colours (both wings).
    var recolored = DrawPlanner.Recolored(
        DrawPlanner.Recolored(plan, "left_wing", "blue"),
        "right_wing", "blue");
    var map = DrawPlanner.ParseMap(
        DrawPlanner.SerializeMap("dragon", recolored))!;
    Check(map.Select(x => x.Name).SequenceEqual(new[] {
              "left_wing", "right_wing", "body", "eye" }) &&
          map.Where(x => x.Name.Contains("wing"))
              .All(x => x.Color == "blue") &&
          map.First(x => x.Name == "eye").Color == "black",
        "v91 saved map = latest plan parts/colours");
    // Preserve gate over latest plan: blue wings present passes,
    // stale red expectation / missing right wing fails by name.
    var floors = map.ToDictionary(x => x.Name, _ => 100);
    var present = map.ToDictionary(x => x.Name, _ => 500);
    var missingRight = present.ToDictionary(
        x => x.Key, x => x.Key == "right_wing" ? 0 : x.Value);
    Check(DrawPlanner.MissingParts(map, present, floors).Count == 0 &&
          DrawPlanner.MissingParts(map, missingRight, floors)
              .SequenceEqual(new[] { "right_wing" }),
        "v91 preserve check uses latest left/right wing parts");
    // Generic wing edit recolours BOTH wings; side-named one only.
    var both = DrawPlanner.ParseEdits(
        "غير لون الجناحين إلى أزرق", plan);
    var one = DrawPlanner.ParseEdits(
        "change the left wing to blue", plan);
    Check(both.Count(x => x.Kind == "recolor") == 2 &&
          both.Select(x => x.Part!.Name).OrderBy(x => x)
              .SequenceEqual(new[] { "left_wing", "right_wing" }) &&
          one.Count(x => x.Kind == "recolor") == 1,
        "v91 generic wing edit = both wings, left-only = one");
}

// ---- v92 clean settle: poll to blank or 6s, not first rect ----
{
    // Early dirty/stable-looking probes keep polling, even
    // white<0.98 (old v90 code broke out on stable rect).
    Check(DrawCanvas.ShouldKeepSettling(700, 0.90, 0.10) &&
          DrawCanvas.ShouldKeepSettling(1100, 0.90, 0.10) &&
          DrawCanvas.ShouldKeepSettling(5900, 0.989, 0.0099),
        "v92 dirty early/stable rect keeps settling");
    // Blank stops immediately, whenever it appears.
    Check(!DrawCanvas.ShouldKeepSettling(700, 0.989, 0) &&
          !DrawCanvas.ShouldKeepSettling(5500, 0.996, 0),
        "v92 blank canvas stops settling");
    // Timeout is a full 6s: still polling just before,
    // stopped at/after, last delay clamped to the deadline.
    Check(DrawCanvas.CleanSettleTimeoutMs == 6000 &&
          DrawCanvas.ShouldKeepSettling(5999, 0.90, 0.10) &&
          !DrawCanvas.ShouldKeepSettling(6000, 0.90, 0.10) &&
          !DrawCanvas.ShouldKeepSettling(7000, 0.90, 0.10) &&
          DrawCanvas.NextSettleDelayMs(5800) == 200 &&
          DrawCanvas.NextSettleDelayMs(6000) == 0 &&
          DrawCanvas.NextSettleDelayMs(0) ==
              DrawCanvas.CleanSettlePollMs,
        "v92 settle timeout 6s with clamped final poll");
    // Simulated sequence: dirty for ~5s, blank late -> the
    // poll loop reaches blank instead of failing early;
    // never-blank sequence ends exactly at 6000ms.
    int Simulate(bool blankLate)
    {
        var elapsed = 700;
        var ratio = 0.90; var colored = 0.10;
        while (DrawCanvas.ShouldKeepSettling(
                   elapsed, ratio, colored))
        {
            elapsed += DrawCanvas.NextSettleDelayMs(elapsed);
            if (blankLate && elapsed >= 5500)
            { ratio = 0.989; colored = 0; }
        }
        return elapsed;
    }
    Check(Simulate(true) >= 5500 && Simulate(true) < 6000 &&
          Simulate(false) == 6000,
        "v92 late blank caught, dirty polls full 6s");
}


// ---- v93 small-part presence + fill scale by area ----
{
    var eyeBox = new DrawCanvas.Rect(1009, 391, 10, 10);
    var headBox = new DrawCanvas.Rect(978, 380, 53, 53);
    var wingBox = new DrawCanvas.Rect(646, 327, 169, 106);
    var tailBox = new DrawCanvas.Rect(477, 434, 169, 70);
    Check(DrawCanvas.PresenceFloor(eyeBox, "circle") == 3 &&
          DrawCanvas.PartPresent(3, eyeBox, "circle") &&
          !DrawCanvas.PartPresent(2, eyeBox, "circle") &&
          !DrawCanvas.PartPresent(0, eyeBox, "circle"),
        "v93 eye present with 3 sampled px, absent below");
    Check(DrawCanvas.PresenceFloor(headBox, "circle") == 56 &&
          DrawCanvas.PresenceFloor(wingBox, "triangle") == 223 &&
          DrawCanvas.PresenceFloor(tailBox, "line") == 59 &&
          DrawCanvas.PresenceFloor(
              new DrawCanvas.Rect(0, 0, 400, 300), "polygon") == 350,
        "v93 presence floor scales by area/shape, capped large");
    Check(DrawCanvas.PreservationOk(3, 3) &&
          DrawCanvas.PreservationOk(5, 3) &&
          !DrawCanvas.PreservationOk(3, 0) &&
          !DrawCanvas.PreservationOk(2000, 400),
        "v93 small part preserved at 3px, vanished eye lost");
    // MissingParts gate with scaled floors: eye=3 passes.
    var plan = DrawPlanner.Parse(
        "{\"parts\":[" +
        "{\"name\":\"body\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.3,0.6],[0.5,0.45],[0.75,0.55],[0.7,0.75]]}," +
        "{\"name\":\"eye\",\"shape\":\"circle\",\"color\":\"black\",\"x\":0.78,\"y\":0.35,\"w\":0.05,\"h\":0.09}]}")!;
    var floors = new Dictionary<string, int>
    {
        ["body"] = DrawCanvas.PresenceFloor(
            new DrawCanvas.Rect(646, 398, 338, 106), "polygon"),
        ["eye"] = DrawCanvas.PresenceFloor(eyeBox, "circle"),
    };
    var counts = new Dictionary<string, int>
        { ["body"] = 4000, ["eye"] = 3 };
    Check(DrawPlanner.MissingParts(plan, counts, floors).Count == 0,
        "v93 preserve gate passes eye at 3 sampled px");
    // Fill verify small: solid 10x10 eye and 6x6 detail.
    const int W = 200, H = 120, Step = 2;
    var px = Enumerable.Repeat(new DrawCanvas.Rgb(255,255,255),
        W * H).ToList();
    var black = new DrawCanvas.Rgb(10, 10, 10);
    for (var y = 50; y < 55; y++)
        for (var x = 50; x < 55; x++) px[y * W + x] = black;
    for (var y = 50; y < 53; y++)
        for (var x = 100; x < 103; x++) px[y * W + x] = black;
    var eyeEv = DrawCanvas.AnalyzeShape(px, W, H, Step,
        new DrawCanvas.PartGeometry("eye", "circle",
            new DrawCanvas.Rect(100, 100, 10, 10)), "black");
    var tinyEv = DrawCanvas.AnalyzeShape(px, W, H, Step,
        new DrawCanvas.PartGeometry("dot", "rectangle",
            new DrawCanvas.Rect(200, 100, 6, 6)), "black");
    Check(eyeEv.Verified && eyeEv.RequiredCount == 12 &&
          eyeEv.InteriorColorSamples >= 3,
        $"v93 filled eye verified count={eyeEv.Count} " +
        $"fill={eyeEv.FillRatio:F2} in={eyeEv.InteriorColorSamples}" +
        $"/{eyeEv.InteriorTotalSamples}");
    Check(tinyEv.Verified && tinyEv.Count < 80,
        $"v93 small filled detail verified count={tinyEv.Count} " +
        $"fill={tinyEv.FillRatio:F2}");
    var noInterior = new DrawCanvas.ShapeEvidence(
        400, 0.9, 0.9, 0.9, 4, 1, 100, 0, 0);
    var fewSamples = new DrawCanvas.ShapeEvidence(
        36, 0.9, 0.8, 0.8, 4, 0.5, 36, 4, 8);
    Check(!noInterior.Verified && fewSamples.Verified,
        "v93 zero interior samples no free fill pass, few solid ok");
}


// ---- v94 erase part with eraser, preserve others, map shrink ----
{
    var json = "{\"parts\":[" +
        "{\"name\":\"left_wing\",\"shape\":\"polygon\",\"color\":\"red\",\"points\":[[0.3,0.5],[0.15,0.15],[0.45,0.2]]}," +
        "{\"name\":\"right_wing\",\"shape\":\"polygon\",\"color\":\"red\",\"points\":[[0.55,0.5],[0.7,0.15],[0.85,0.35]]}," +
        "{\"name\":\"body\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.3,0.6],[0.5,0.45],[0.75,0.55],[0.7,0.75]]}," +
        "{\"name\":\"tail\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.08,0.72],[0.3,0.58],[0.34,0.72]]}," +
        "{\"name\":\"head\",\"shape\":\"circle\",\"color\":\"green\",\"x\":0.72,\"y\":0.28,\"w\":0.2,\"h\":0.3}]}";
    var plan = DrawPlanner.Parse(json)!;
    var erase = DrawPlanner.ParseEdits("احذف الذيل", plan);
    Check(erase.Count == 1 && erase[0].Kind == "erase" &&
          erase[0].Part?.Name == "tail" &&
          erase[0].Tool == "eraser" &&
          erase[0].Color == "green",
        "v94 احذف الذيل = erase tail with eraser");
    var erase2 = DrawPlanner.ParseEdits(
        "امسح الجناح الأحمر بالممحاة", plan);
    Check(erase2.Count == 2 &&
          erase2.All(x => x.Kind == "erase") &&
          erase2.Select(x => x.Part!.Name).OrderBy(x => x)
              .SequenceEqual(new[] { "left_wing", "right_wing" }),
        "v94 امسح الجناح الأحمر = erase both wings, red is descriptor not recolour, no redundant tool step");
    var compound = DrawPlanner.ParseEdits(
        "احذف الذيل وغير الجسم لبنفسجي", plan);
    Check(compound.Count == 2 &&
          compound[0].Kind == "erase" &&
          compound[0].Part?.Name == "tail" &&
          compound[1].Kind == "recolor" &&
          compound[1].Part?.Name == "body" &&
          compound[1].Color == "purple",
        "v94 erase + recolour compound in order, recolour still works");
    var en = DrawPlanner.ParseEdits("delete the left wing", plan);
    Check(en.Count == 1 && en[0].Kind == "erase" &&
          en[0].Part?.Name == "left_wing",
        "v94 delete left wing = one wing only");
    Check(AppKnowledge.IsEditRequest("احذف الذيل") &&
          !AppKnowledge.WantsCleanCanvas("امسح الذيل وارسم") &&
          DrawCanvas.ToolTargetThickness("eraser") == 25 &&
          DrawCanvas.FindTool(new List<BbElement> {
              new("الممحاة", "ListItem", X: 60, Y: 200,
                  Width: 40, Height: 40, Selected: true) },
              "eraser")?.Selected == true,
        "v94 erase is edit (never clean), eraser thick + selected by name");
    Check(DrawCanvas.EraseGone(4000, 20, 0.01) &&
          DrawCanvas.EraseGone(4000, 150, 0.04) &&
          !DrawCanvas.EraseGone(4000, 2000, 0.5) &&
          !DrawCanvas.EraseGone(4000, 20, 0.5),
        "v94 erase gone gate: near-zero + fill collapsed");
    // Map shrinks: removed part gone, 1-part and 0-part maps load.
    var shrunk = DrawPlanner.Removed(plan, "tail");
    var map = DrawPlanner.ParseMap(
        DrawPlanner.SerializeMap("dragon", shrunk))!;
    Check(map.Count == plan.Count - 1 &&
          map.All(x => x.Name != "tail"),
        "v94 map updated without erased part");
    var one = DrawPlanner.ParseMap(DrawPlanner.SerializeMap(
        "dragon", shrunk.Take(1).ToList()))!;
    var zero = DrawPlanner.ParseMap(DrawPlanner.SerializeMap(
        "dragon", Array.Empty<PlanPart>()))!;
    Check(one.Count == 1 && zero.Count == 0 &&
          DrawPlanner.ParseEdits("احذف الذيل", map).Count == 0,
        "v94 1/0-part stored map loads, erased part not re-targeted");
}

// ---- v95 map follows strokes before verify (recolour + erase) ----
{
    var json = "{\"parts\":[" +
        "{\"name\":\"body\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.3,0.6],[0.5,0.45],[0.75,0.55],[0.7,0.75]]}," +
        "{\"name\":\"tail\",\"shape\":\"polygon\",\"color\":\"green\",\"points\":[[0.08,0.72],[0.3,0.58],[0.34,0.72]]}," +
        "{\"name\":\"head\",\"shape\":\"circle\",\"color\":\"green\",\"x\":0.72,\"y\":0.28,\"w\":0.2,\"h\":0.3}]}";
    var plan = DrawPlanner.Parse(json)!;
    // Recolour strokes landed, verify then FAILS (fringe):
    // stored map must already say purple, others untouched.
    var verifyOk = false;
    var afterRecolor = DrawPlanner.AfterEditStrokes(
        plan, "body", "purple");
    var map1 = DrawPlanner.ParseMap(
        DrawPlanner.SerializeMap("dragon", afterRecolor))!;
    Check(!verifyOk &&
          map1.First(x => x.Name == "body").Color == "purple" &&
          map1.First(x => x.Name == "tail").Color == "green" &&
          map1.Count == plan.Count,
        "v95 recolour strokes -> map purple before verify, verify fail keeps it");
    // Second pass strokes: idempotent, same map.
    var again = DrawPlanner.AfterEditStrokes(
        afterRecolor, "body", "purple");
    Check(again.Select(x => x.Name + ":" + x.Color)
              .SequenceEqual(afterRecolor.Select(
                  x => x.Name + ":" + x.Color)),
        "v95 recolour second pass idempotent");
    // Erase strokes landed, verify then FAILS (partial):
    // stored map must already drop the tail.
    var afterErase = DrawPlanner.AfterEditStrokes(
        afterRecolor, "tail", null);
    var map2 = DrawPlanner.ParseMap(
        DrawPlanner.SerializeMap("dragon", afterErase))!;
    Check(!verifyOk && map2.All(x => x.Name != "tail") &&
          map2.First(x => x.Name == "body").Color == "purple" &&
          DrawPlanner.ParseEdits("احذف الذيل", map2).Count == 0,
        "v95 erase strokes -> map drops part before verify, verify fail keeps it gone");
    var eraseAgain = DrawPlanner.AfterEditStrokes(
        afterErase, "tail", null);
    Check(eraseAgain.Count == afterErase.Count,
        "v95 erase second pass idempotent");
}

// ---- v96 blank colored=0.0106 at white=0.989: bottom shadow ----
{
    // Live: blank canvas persistently white=0.989,
    // colored=0.0106 (~one full-width sampled row counted).
    // Scene: full-screen sampled grid, live canvas rect
    // 384,248,864x372 (sampled x96..312, y62..155).
    const int W = 342, H = 192;
    var rect = new DrawCanvas.Rect(384, 248, 864, 372);
    List<DrawCanvas.Rgb> Blank() => Enumerable.Repeat(
        new DrawCanvas.Rgb(255,255,255), W*H).ToList();
    // Deep bottom shadow band: saturated enough to count
    // (spread 80) and reaching 36px above the canvas
    // bottom (sampled rows 146..150) — inside the old
    // symmetric 16px inset, inside the new bottom trim.
    var px = Blank();
    for (var y = 146; y <= 150; y++)
        for (var x = 96; x < 312; x++)
            px[y * W + x] = new DrawCanvas.Rgb(160, 110, 80);
    var shadow = DrawCanvas.ProbeColored(px, W, H, rect, step: 4);
    Check(shadow.Share <= 0.0005 &&
          DrawCanvas.IsBlankCanvas(0.989, shadow.Share) &&
          shadow.BottomExcluded > 500 &&
          shadow.Sample == "none",
        $"v96 deep bottom shadow trimmed blank colored={shadow.Share:F4} excluded={shadow.BottomExcluded}");
    // Warm low-saturation shadow gradient in the core
    // (spread 45) no longer counts at the raised floor,
    // while pale real pen colours still do.
    Check(!DrawCanvas.IsColoredPixel(new DrawCanvas.Rgb(170, 140, 125)) &&
          !DrawCanvas.IsColoredPixel(new DrawCanvas.Rgb(150, 125, 105)) &&
          DrawCanvas.IsColoredPixel(new DrawCanvas.Rgb(120, 220, 140)) &&
          DrawCanvas.IsColoredPixel(new DrawCanvas.Rgb(255, 180, 200)) &&
          DrawCanvas.IsColoredPixel(new DrawCanvas.Rgb(190, 140, 90)) &&
          DrawCanvas.IsColoredPixel(new DrawCanvas.Rgb(40, 40, 40)),
        "v96 saturation floor 64: warm shadow out, pale pen + dark in");
    var pxWarm = Blank();
    for (var y = 100; y < 104; y++)
        for (var x = 96; x < 312; x++)
            pxWarm[y * W + x] = new DrawCanvas.Rgb(170, 140, 125);
    Check(DrawCanvas.ColoredShare(pxWarm, W, H, rect, step: 4) == 0,
        "v96 warm shadow band in core not coloured");
    // Thin line kept: diagonal through the core is dirty,
    // and the probe sample carries its locations/RGB.
    var pxLine = Blank();
    for (var i = 0; i < 80; i++)
        pxLine[(70 + i / 2) * W + 110 + i] =
            new DrawCanvas.Rgb(120, 220, 140);
    var line = DrawCanvas.ProbeColored(pxLine, W, H, rect, step: 4);
    Check(line.Share > 0.0005 &&
          !DrawCanvas.IsBlankCanvas(0.996, line.Share) &&
          line.Count >= 40 &&
          line.Sample.Contains("440,280:120,220,140/s100") &&
          line.Sample.Contains(";"),
        $"v96 thin core line dirty colored={line.Share:F4} sample={line.Sample}");
    // A line rising out of the bottom trim into the core
    // is still caught (trim hides shadow, not strokes).
    var pxRise = Blank();
    for (var y = 110; y <= 152; y++)
        pxRise[y * W + 200] = new DrawCanvas.Rgb(220, 40, 40);
    var rise = DrawCanvas.ProbeColored(pxRise, W, H, rect, step: 4);
    Check(rise.Share > 0.0005 && rise.BottomExcluded > 0,
        $"v96 stroke rising from bottom trim dirty colored={rise.Share:F4}");
}

// ---- v97 stroke probe small segment: 6/6 coverage 1.0 failed ----
// Live: samples=6 changed=6 coverage=1.00 verified=False. Root:
// Verified demanded Samples>=8, but ProbeSegment's minimum
// segment is 40px and sampling is every ~8px, so a narrow
// part's probe can only ever yield 6 samples — unpassable by
// construction, however well the stroke landed.
{
    // Threshold shape: scaled floors, same coverage gate.
    Check(new DragStroke.SegmentEvidence(6, 6, 1.0).Verified &&
          new DragStroke.SegmentEvidence(5, 4, 0.8).Verified &&
          new DragStroke.SegmentEvidence(20, 12, 0.6).Verified &&
          !new DragStroke.SegmentEvidence(6, 3, 0.5).Verified &&
          !new DragStroke.SegmentEvidence(8, 4, 0.5).Verified &&
          !new DragStroke.SegmentEvidence(4, 4, 1.0).Verified &&
          !new DragStroke.SegmentEvidence(6, 0, 0.0).Verified,
        "v97 probe verified scales: 6/6 passes, dot/partial/tiny fail");
    // Small part (53px head) -> 40px probe segment -> 6 samples.
    var head = new DrawCanvas.PartGeometry("head", "circle",
        new DrawCanvas.Rect(900, 300, 53, 53));
    var (pf, pt) = DrawCanvas.ProbeSegment(head);
    Check(pt.X - pf.X == 40,
        $"v97 small head probe segment is 40px ({pf.X}->{pt.X})");
    // Live geometry: step-2 capture, stroke along the segment.
    const int W = 683, H = 384;
    List<DrawCanvas.Rgb> Blank() => Enumerable.Repeat(
        new DrawCanvas.Rgb(255, 255, 255), W * H).ToList();
    var before = Blank();
    var drawn = Blank();
    for (var x = pf.X / 2; x <= pt.X / 2; x++)
        for (var dy = -2; dy <= 2; dy++)
            drawn[(pf.Y / 2 + dy) * W + x] =
                new DrawCanvas.Rgb(240, 200, 40);
    var ev = DragStroke.AnalyzeSegment(before, drawn,
        W, H, 2, pf, pt, "yellow");
    Check(ev.Samples == 6 && ev.Changed == 6 &&
          ev.Coverage >= 0.99 && ev.Verified,
        $"v97 live shape samples={ev.Samples} changed={ev.Changed} coverage={ev.Coverage:F2} verified");
    // A single press dot at the segment start still fails:
    // it can only reach the first 1-2 of the 6 samples.
    var dot = Blank();
    for (var y = pf.Y / 2 - 3; y <= pf.Y / 2 + 3; y++)
        for (var x = pf.X / 2 - 3; x <= pf.X / 2 + 3; x++)
            dot[y * W + x] = new DrawCanvas.Rgb(240, 200, 40);
    var evDot = DragStroke.AnalyzeSegment(before, dot,
        W, H, 2, pf, pt, "yellow");
    Check(!evDot.Verified && evDot.Changed < 4,
        $"v97 press dot on small segment fails changed={evDot.Changed}/{evDot.Samples}");
    Check(!DragStroke.AnalyzeSegment(before, before,
              W, H, 2, pf, pt, "yellow").Verified,
        "v97 unchanged small segment fails probe");
}

// ---- v98 eye repair count=68 fill=0.10 vs presence floor 3 ----
// Live: redrawn 10x10 eye failed generic verify on fill
// (0.10 < 0.20) although sampled count 68/4=17 >> floor 3,
// so repair of a lost small part could never verify.
{
    var eyeBox = new DrawCanvas.Rect(1009, 391, 10, 10);
    var live = new DrawCanvas.ShapeEvidence(
        68, 0.9, 1.0, 1.0, 4, 0.10, 100, 2, 20);
    Check(!live.Verified &&
          DrawCanvas.PresenceFloor(eyeBox, "circle") == 3 &&
          DrawCanvas.IsSmallPart(eyeBox) &&
          DrawCanvas.RepairVerified(live, eyeBox, "circle"),
        "v98 live eye repair count=68 fill=0.10 repair-verifies, generic still fails");
    // Below presence / no interior / fill too low: no pass.
    var belowFloor = new DrawCanvas.ShapeEvidence(
        8, 0.9, 1.0, 1.0, 4, 0.10, 100, 1, 10);
    var noInterior = new DrawCanvas.ShapeEvidence(
        68, 0.9, 1.0, 1.0, 4, 0.10, 100, 0, 20);
    var sparse = new DrawCanvas.ShapeEvidence(
        68, 0.9, 1.0, 1.0, 4, 0.05, 100, 1, 20);
    var absent = new DrawCanvas.ShapeEvidence(
        0, 0, 0, 0, 0, 0, 100, 0, 20);
    Check(!DrawCanvas.RepairVerified(belowFloor, eyeBox, "circle") &&
          !DrawCanvas.RepairVerified(noInterior, eyeBox, "circle") &&
          !DrawCanvas.RepairVerified(sparse, eyeBox, "circle") &&
          !DrawCanvas.RepairVerified(absent, eyeBox, "circle"),
        "v98 small repair below floor/no interior/sparse/absent fails");
    // Large part: no scaled-down repair gate; a genuinely
    // verified large part still repair-verifies.
    var headBox = new DrawCanvas.Rect(978, 380, 53, 53);
    var headSparse = new DrawCanvas.ShapeEvidence(
        68, 0.9, 1.0, 1.0, 4, 0.10, 53 * 53, 2, 20);
    var headSolid = new DrawCanvas.ShapeEvidence(
        2400, 0.98, 1.0, 1.0, 4, 0.8, 53 * 53, 400, 500);
    Check(!DrawCanvas.IsSmallPart(headBox) &&
          !DrawCanvas.RepairVerified(headSparse, headBox, "circle") &&
          DrawCanvas.RepairVerified(headSolid, headBox, "circle"),
        "v98 large repair keeps generic gate, solid large passes");
    // Boundary: 20x20 is small, 21px on either axis is not.
    Check(DrawCanvas.IsSmallPart(
              new DrawCanvas.Rect(0, 0, 20, 20)) &&
          !DrawCanvas.IsSmallPart(
              new DrawCanvas.Rect(0, 0, 21, 20)) &&
          !DrawCanvas.IsSmallPart(
              new DrawCanvas.Rect(0, 0, 20, 21)),
        "v98 small-part boundary 20x20");
}


// ---- v99 blank probe counted our own overlay + بالممحاة ----
// Live blank sample: dark pointer label at canvas centre +
// red dot on an otherwise blank canvas. Probe now parks the
// pointer and masks own-window/footprint rects before maths.
{
    const int W = 342, H = 192;
    var rect = new DrawCanvas.Rect(384, 248, 864, 372);
    List<DrawCanvas.Rgb> Blank() => Enumerable.Repeat(
        new DrawCanvas.Rgb(255,255,255), W*H).ToList();
    // Dark label blob at centre (sampled x150..190,y95..110)
    // + red dot, exactly the live contamination shape.
    var px = Blank();
    for (var y = 95; y <= 110; y++)
        for (var x = 150; x <= 190; x++)
            px[y * W + x] = new DrawCanvas.Rgb(31, 20, 32);
    px[100 * W + 205] = new DrawCanvas.Rgb(242, 84, 91);
    var dirty = DrawCanvas.ProbeColored(px, W, H, rect, step: 4);
    Check(!DrawCanvas.IsBlankCanvas(0.99, dirty.Share) &&
          dirty.Count > 500,
        $"v99 overlay blob alone reads dirty colored={dirty.Share:F4}");
    // Mask pointer footprint (target at label's left, 600,380)
    // + a capsule rect: blank again, mask counted.
    var masked = DrawCanvas.MaskOverlayRects(px, W, H, 4,
        new[] { DrawCanvas.PointerFootprint(600, 380),
                new DrawCanvas.Rect(560, 18, 246, 64) });
    var clean = DrawCanvas.ProbeColored(px, W, H, rect, step: 4);
    Check(masked > 500 && clean.Count == 0 &&
          DrawCanvas.IsBlankCanvas(1.0, clean.Share),
        $"v99 masked overlay blank masked={masked} colored={clean.Share:F4}");
    // Real ink OUTSIDE the footprint still reads dirty after
    // masking (mask hides our UI, not strokes).
    var pxInk = Blank();
    for (var i = 0; i < 80; i++)
        pxInk[(70 + i / 2) * W + 110 + i] =
            new DrawCanvas.Rgb(120, 220, 140);
    DrawCanvas.MaskOverlayRects(pxInk, W, H, 4,
        new[] { DrawCanvas.PointerFootprint(600, 380) });
    Check(DrawCanvas.ColoredShare(pxInk, W, H, rect, step: 4)
              > 0.0005,
        "v99 real line outside footprint stays dirty");
    // Footprint geometry: covers arrow+label, bounded.
    var fp = DrawCanvas.PointerFootprint(683, 434);
    Check(fp.Contains(683, 434) && fp.Contains(683 + 180, 434 + 60) &&
          fp.Width <= 340 && fp.Height <= 200,
        "v99 pointer footprint covers label, bounded");
    // «احذف الذيل بالممحاة»: erase step only, NO tool step.
    var plan = new List<PlanPart>
    {
        new("tail", "polygon", "green", 0.1, 0.5, 0.2, 0.2,
            Array.Empty<(double, double)>()),
        new("body", "polygon", "green", 0.3, 0.4, 0.4, 0.3,
            Array.Empty<(double, double)>()),
        new("head", "circle", "green", 0.75, 0.35, 0.1, 0.15,
            Array.Empty<(double, double)>()),
    };
    var eraseOnly = DrawPlanner.ParseEdits(
        "احذف الذيل بالممحاة", plan);
    Check(eraseOnly.Count == 1 &&
          eraseOnly[0].Kind == "erase" &&
          eraseOnly[0].Part!.Name == "tail" &&
          eraseOnly.All(x => x.Kind != "tool"),
        "v99 احذف الذيل بالممحاة = erase only, no tool step");
    var compound = DrawPlanner.ParseEdits(
        "احذف الذيل بالممحاة وغير لون الجسم إلى بنفسجي", plan);
    Check(compound.Count == 2 &&
          compound[0].Kind == "erase" &&
          compound[1].Kind == "recolor" &&
          compound.All(x => x.Kind != "tool"),
        "v99 erase بالممحاة + recolour compound, no tool step");
    var toolOnly = DrawPlanner.ParseEdits(
        "غير القلم إلى الممحاة", plan);
    Check(toolOnly.Count == 1 && toolOnly[0].Kind == "tool" &&
          toolOnly[0].Tool == "eraser",
        "v99 plain tool switch to eraser still a tool step");
}

// v100: NativeInput must declare GetWindowRect exactly once —
// two overloads differing only by out-struct type (NativeRect vs
// RECT) made every `out var` call ambiguous (CS0121) and broke
// the build. Source scan, since NativeInput is WinForms-side.
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    string? src = null;
    while (dir is not null && src is null)
    {
        var cand = Path.Combine(dir.FullName,
            "src", "AeroPilot", "NativeInput.cs");
        if (File.Exists(cand)) src = File.ReadAllText(cand);
        dir = dir.Parent;
    }
    Check(src is not null, "v100 NativeInput.cs located");
    if (src is not null)
    {
        var decls = System.Text.RegularExpressions.Regex.Matches(
            src, @"extern\s+bool\s+GetWindowRect\s*\(").Count;
        Check(decls == 1,
            "v100 GetWindowRect declared once in NativeInput");
        Check(!src.Contains("NativeRect"),
            "v100 duplicate NativeRect struct removed");
    }
}


// ---- v101 probe on already-coloured segment + old>40 retry ----
// Recolour retry: probe segment centre already target colour,
// stroking changes nothing -> probe aborted a working edit.
// And old_pixels>40 only failed verify, no second pass.
{
    const int W = 683, H = 384;
    var head = new DrawCanvas.PartGeometry("head", "circle",
        new DrawCanvas.Rect(978, 380, 53, 53));
    var (pf, pt) = DrawCanvas.ProbeSegment(head);
    List<DrawCanvas.Rgb> Blank() => Enumerable.Repeat(
        new DrawCanvas.Rgb(255, 255, 255), W * H).ToList();
    void Paint(List<DrawCanvas.Rgb> px, int x0, int x1,
        DrawCanvas.Rgb c)
    {
        for (var x = x0; x <= x1; x++)
            for (var dy = -2; dy <= 2; dy++)
                px[(pf.Y / 2 + dy) * W + x] = c;
    }
    var purple = new DrawCanvas.Rgb(185, 60, 190);
    // Fully already purple, unchanged after probe stroke:
    // skip-probe fallback, union evidence verifies.
    var already = Blank();
    Paint(already, pf.X / 2, pt.X / 2, purple);
    var pre = DragStroke.SegmentAlreadyColored(
        already, W, H, 2, pf, pt, "purple");
    var evSame = DragStroke.AnalyzeSegment(
        already, already, W, H, 2, pf, pt, "purple");
    Check(pre.SkipProbe && pre.AlreadyColored >= 4 &&
          evSame.Changed == 0 && evSame.Verified,
        $"v101 already-coloured segment skips probe already={pre.AlreadyColored}/{pre.Samples}");
    // Half already purple, stroke paints the rest: union.
    var half = Blank();
    Paint(half, pf.X / 2, pf.X / 2 + 6, purple);
    var halfAfter = Blank();
    Paint(halfAfter, pf.X / 2, pt.X / 2, purple);
    var evHalf = DragStroke.AnalyzeSegment(
        half, halfAfter, W, H, 2, pf, pt, "purple");
    Check(!DragStroke.SegmentAlreadyColored(
              half, W, H, 2, pf, pt, "purple").SkipProbe &&
          evHalf.Verified && evHalf.Changed >= 1 &&
          evHalf.AlreadyColored >= 1,
        $"v101 half-already + half-painted union verifies changed={evHalf.Changed} already={evHalf.AlreadyColored}");
    // A coloured dot only: no skip, unchanged still fails.
    var dot = Blank();
    Paint(dot, pf.X / 2, pf.X / 2 + 2, purple);
    Check(!DragStroke.SegmentAlreadyColored(
              dot, W, H, 2, pf, pt, "purple").SkipProbe &&
          !DragStroke.AnalyzeSegment(
              Blank(), Blank(), W, H, 2, pf, pt, "purple")
              .Verified,
        "v101 dot-only no skip, blank unchanged fails");
    // Second-pass trigger: full-size but fringe old>40 retries;
    // exactly at limit does not; partial always retries.
    Check(DrawCanvas.RecolorNeedsSecondPass(true, 41) &&
          !DrawCanvas.RecolorNeedsSecondPass(true, 40) &&
          !DrawCanvas.RecolorNeedsSecondPass(true, -1) &&
          DrawCanvas.RecolorNeedsSecondPass(false, 0) &&
          DrawCanvas.RecolorOldPixelLimit == 40,
        "v101 recolor second pass on old>40 or not full size");
    // DeepAgent wiring (WinForms side): skip log + trigger.
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    string? src = null;
    while (dir is not null && src is null)
    {
        var cand = Path.Combine(dir.FullName,
            "src", "AeroPilot", "DeepAgent.cs");
        if (File.Exists(cand)) src = File.ReadAllText(cand);
        dir = dir.Parent;
    }
    Check(src is not null &&
          src.Contains("stroke_probe_skipped") &&
          src.Contains("reason=already_colored") &&
          src.Contains("RecolorNeedsSecondPass") &&
          src.Contains("recolor_verify pass=2"),
        "v101 DeepAgent probe-skip + old-pixel retry wired");
}

// v103: numbered marks and id rebinding.
{
    Check(Marks.KeepUnnamed("Button", 24, 24) && !Marks.KeepUnnamed("Pane", 24, 24)
          && !Marks.KeepUnnamed("Button", 2, 2), "v103 unnamed icon buttons kept");
    var popup = new List<MarkRect> { new(0, 0, 100, 100) };
    var picked = Marks.Select(new[]
    {
        new MarkItem(1, "a", "Button", 10, 10, 20, 20),
        new MarkItem(2, "b", "Button", 10, 10, 20, 20, Popup: true),
        new MarkItem(3, "c", "Button", 500, 500, 20, 20),
        new MarkItem(4, "pane", "Pane", 0, 0, 1000, 700),
        new MarkItem(5, "off", "Button", 5000, 10, 20, 20),
    }, popup, 1366, 768);
    Check(picked.Select(m => m.Id).SequenceEqual(new[] { 2, 3 }),
        "v103 marks skip covered, huge, offscreen");
    var old = new MarkItem(12, "OK", "Button", 100, 100, 40, 20);
    var later = new[]
    {
        new MarkItem(12, "Delete", "Button", 100, 100, 40, 20),
        new MarkItem(15, "OK", "Button", 100, 102, 40, 20),
    };
    Check(Marks.Rebind(old, later) == 15, "v103 rebind follows the element, not the number");
    Check(Marks.Rebind(old, later.Take(1).ToList()) is null, "v103 rebind gone = null");
    var icon = new MarkItem(3, "", "Button", 100, 100, 20, 20);
    Check(Marks.Rebind(icon, new[] { icon with { Id = 9, X = 300 } }) is null,
        "v103 rebind unnamed only in place");
}

// v105: detailed journal writes one timeline plus images.
{
    var root = Path.Combine(Path.GetTempPath(), "af-j-" + Guid.NewGuid());
    Journal.Init(root);
    Journal.Event("HEARD", "مرحبا\nسطر");
    new StageLog().Line("stage_x", "a=1");
    Journal.Image("shot", new byte[] { 1, 2 });
    var text = File.ReadAllText(Path.Combine(Journal.Folder!, "trace.log"));
    Check(text.Contains("HEARD مرحبا") && text.Contains("stage_x a=1") &&
          Directory.GetFiles(Journal.Folder!, "*.jpg").Length == 1,
        "v105 journal keeps text, stages and images");
    Directory.Delete(root, true);
}

// v118: Arabic notepad compound split, filler/quote stripping, save parsing.
{
    var v118Clauses = Compound.SplitClauses(
        "افتح النوت واكتب فيها \"Hello World\" واحفظها على سطح المكتب");
    Check(v118Clauses.Count == 3 &&
          FastCommands.TryParse(v118Clauses[0]) is { Action: FastAction.OpenApp, Argument: "notepad" } &&
          FastCommands.TryParse(v118Clauses[1]) is { Action: FastAction.TypeText, Argument: "Hello World" } &&
          FastCommands.TryParse(v118Clauses[2]) is { Action: FastAction.Save, Location: "desktop", Argument: "" },
        "v118 notepad compound split + type strips filler/quotes + save desktop");
    Check(FastCommands.TryParse("احفظها باسم تقرير على سطح المكتب") is
          { Action: FastAction.Save, Argument: "تقرير", Location: "desktop" },
        "v118 save with explicit name and desktop location");
    Check(FastCommands.TryParse("احفظ") is
          { Action: FastAction.Save, Argument: "", Location: "" },
        "v118 plain save stays simple ctrl+s");
    var dailyClauses = Compound.SplitClauses(
        "افتح المفكرة واكتب hllo world واحفظها على سطح المكتب");
    Check(dailyClauses.Count == 3 &&
          FastCommands.TryParse(dailyClauses[1]) is { Action: FastAction.TypeText, Argument: "hllo world" } &&
          FastCommands.TryParse(dailyClauses[2]) is { Action: FastAction.Save, Location: "desktop" },
        "v118 daily task text splits into open, type, and save");
    Check(FastCommands.TryParse("اكتب جواها مرحبا") is
          { Action: FastAction.TypeText, Argument: "مرحبا" },
        "v118 type strips colloquial filler جواها");
    Check(FastCommands.TryParse("افتح النوت") is
          { Action: FastAction.OpenApp, Argument: "notepad" },
        "v118 notepad alias النوت");
}

// v119: In-app updater version/checksum helpers and clean defaults.
{
    Check(VersionCheck.Parse("v1.2.3") > VersionCheck.Parse("1.1.9"),
        "v119 semver parses v-prefix and compares newer");
    Check(VersionCheck.IsNewer("1.0.0", "v1.1.0") &&
          !VersionCheck.IsNewer("1.1.0", "v1.1.0") &&
          !VersionCheck.IsNewer("1.2.0", "v1.1.0"),
        "v119 IsNewer strictly checks newer versions");
    var sampleSums =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  AeroPilot-Setup.exe\n" +
        "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210 *AeroPilot-Portable.zip\n";
    Check(VersionCheck.ExtractSha256(sampleSums, "AeroPilot-Setup.exe") ==
          "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" &&
          VersionCheck.ExtractSha256(sampleSums, "AeroPilot-Portable.zip") ==
          "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210" &&
          VersionCheck.ExtractSha256(sampleSums, "missing.zip") is null,
        "v119 SHA256 manifest lookup parses both plain and binary lines");
    var fresh = new AppSettings();
    Check(!fresh.DetailedLog && !fresh.OnboardingCompleted && fresh.KeepInTray &&
          fresh.RequireApprovalForDestructive && fresh.RequireApprovalTerminalPayment &&
          !fresh.AutoMode && !fresh.StartWithWindows,
        "v119 clean install defaults keep logging off, guide ready, and approvals on");
}

// v120: Interactive Explain & Step-by-Step Coach system.
{
    var ex = CoachGuide.TryDetect("ماذا يفعل هذا الزر؟");
    Check(ex is { Mode: CoachMode.Explain }, "v120 explain intent detected ar");
    var exEn = CoachGuide.TryDetect("What does this button do?");
    Check(exEn is { Mode: CoachMode.Explain }, "v120 explain intent detected en");
    var co = CoachGuide.TryDetect("قل لي كيف أكبر الخط");
    Check(co is { Mode: CoachMode.Coach }, "v120 coach intent detected ar");
    var coEn = CoachGuide.TryDetect("Teach me how to export a PDF");
    Check(coEn is { Mode: CoachMode.Coach }, "v120 coach intent detected en");
    Check(CoachGuide.TryDetect("افتح المفكرة") is null, "v120 normal command not coach");

    var planJson =
        "{\"mode\":\"coach\",\"heading\":\"تكبير الخط\",\"steps\":[" +
        "{\"number\":1,\"title\":\"افتح قائمة الحجم\",\"body\":\"اضغط هنا لفتح خيارات حجم الخط.\",\"element_id\":12,\"target_label\":\"Font Size\",\"shape\":\"circle\",\"card_style\":\"callout\",\"accent\":\"#9B86FF\",\"x\":300,\"y\":120,\"w\":80,\"h\":32}," +
        "{\"number\":2,\"title\":\"اختر الحجم الأكبر\",\"body\":\"اختر 18 أو 24 لتكبير النص.\",\"element_id\":0,\"target_label\":\"24\",\"shape\":\"arrow\",\"card_style\":\"badge\",\"accent\":\"#4CD4B0\",\"x\":300,\"y\":260,\"w\":64,\"h\":28}" +
        "]}";
    var plan = CoachGuide.ParsePlanJson(planJson, CoachMode.Coach);
    Check(plan is not null && plan.Mode == CoachMode.Coach && plan.Steps.Count == 2 &&
          plan.Steps[0].Shape == "circle" && plan.Steps[0].CardStyle == "callout" &&
          plan.Steps[1].Shape == "arrow" && plan.Steps[1].CardStyle == "badge" &&
          plan.Steps[0].AccentHex == "#9B86FF" && plan.Steps[1].AccentHex == "#4CD4B0",
        "v120 dynamic model-chosen shape, card_style, and accent parsed");

    var s1 = CoachGuide.ResolveBounds(plan!.Steps[0], 1000, 1000, uiaX: 200, uiaY: 100, uiaW: 60, uiaH: 30);
    var s2 = CoachGuide.ResolveBounds(plan.Steps[1], 1000, 1000);
    var sess = new CoachSession(plan with { Steps = new[] { s1, s2 } });
    Check(sess.Current?.Number == 1 && !sess.HandleClick(800, 800) && sess.Current?.Number == 1,
        "v120 click outside target does not advance step");
    Check(sess.HandleClick(230, 115) && sess.Current?.Number == 2 && !sess.IsCompleted,
        "v120 click inside step 1 advances to step 2");
    Check(sess.HandleClick(320, 270) && sess.IsCompleted && !sess.IsActive,
        "v120 click inside final step completes coaching tour");

    var t1 = DirectTools.Parse("explain_element", new Dictionary<string, string> { ["query"] = "ماذا يفعل زر الحفظ" }, out _);
    var t2 = DirectTools.Parse("start_coach", new Dictionary<string, string> { ["query"] = "كيف أكبر الخط" }, out _);
    Check(t1?.Name == "explain_element" && t2?.Name == "start_coach",
        "v120 direct tools explain_element and start_coach parse");
}

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} FAILURES");
return failures == 0 ? 0 : 1;
