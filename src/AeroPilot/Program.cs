using System.Runtime.InteropServices;
using System.Text.Json;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>
/// Host wiring the fast/deep split:
/// typed/voice exact commands -> fast lane (no model);
/// conversation -> Gemini Live stream; desktop work -> deep agent background.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Headless text mode (--command/--commands): same settings,
        // log, key and typed pipeline as the GUI, no capsule shown,
        // exit 0 only if every command succeeded. Null = GUI.
        var headless = HeadlessArgs.Parse(args);
        if (headless is not null) AttachParentConsole();
        ApplicationConfiguration.Initialize();

        var settings = LoadSettings();
        if (headless is not null)
        {
            // Approval policy, in-memory only (headless never saves
            // settings): auto-approve only with --yes. Without it,
            // AutoMode is off and approval is required, so every
            // destructive/send step reaches the ask func below,
            // which denies (ask=false) and logs it — never a prompt.
            settings.AutoMode = headless.Yes;
            if (!headless.Yes)
            {
                settings.RequireApprovalForDestructive = true;
                settings.RequireApprovalTerminalPayment = true;
            }
        }
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AeroPilot", "application.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var log = new StageLog(logPath);
        if (settings.DetailedLog)
        {
            Journal.Init(Path.Combine(Path.GetDirectoryName(logPath)!, "trace"));
            Journal.Capture = (x, y) => ScreenCapture.Capture(0, 60, "fullscreen",
                new[] { new MarkItem(0, "", "point", x - 9, y - 9, 18, 18) }).Marked;
            log.Line("detailed_log", $"folder={Journal.Folder}");
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => log.Line("ui_exception", e.Exception.ToString());
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Line("unhandled_exception", e.ExceptionObject?.ToString() ?? "unknown");
        TaskScheduler.UnobservedTaskException += (_, e) => { log.Line("unobserved_task_exception", e.Exception.ToString()); e.SetObserved(); };
        log.Line("startup", headless is null ? "settings loaded, creating capsule" : "settings loaded, headless: no capsule window");
        if (headless is not null)
            log.Line("headless_start",
                $"commands={headless.Commands.Count} " +
                $"file={headless.CommandsFile ?? "-"} yes={headless.Yes} " +
                $"error={headless.Error ?? "-"}");

        var capsule = new CapsuleForm(settings, log, headless: headless is not null);
        NativeInput.RunWithoutOwnHotkeys = capsule.RunWithoutHotkeys;
        string T(string ar, string en) => settings.UiLanguage == "en" ? en : ar;
        var arrow = new ArrowOverlay(settings, log);
        var coachOverlay = new CoachOverlay(settings, log);
        var coach = new CoachRunner(settings, log, coachOverlay);
        SettingsForm? settingsForm = null;
        NotifyIcon? tray = null;
        void SaveSettings()
        {
            // Settings live in %LocalAppData%\AeroPilot so user edits (API
            // provider, theme, toggles) survive new version folders and
            // are never overwritten by shipped defaults.
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
            }
            catch { /* disk unavailable: keep running with in-memory settings */ }
            capsule.RefreshTheme();
            if (tray is not null) tray.Visible = settings.KeepInTray;
        }
        capsule.SettingsRequested += () =>
        {
            settingsForm ??= new SettingsForm(settings, SaveSettings, logPath);
            settingsForm.Show();
            settingsForm.BringToFront();
            settingsForm.Activate();
        };
        if (headless is null)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add(T("إظهار الكبسولة", "Show Capsule"), null, (_, _) => { capsule.Show(); capsule.Activate(); });
            menu.Items.Add(T("الإعدادات", "Settings"), null, (_, _) =>
            {
                settingsForm ??= new SettingsForm(settings, SaveSettings, logPath);
                settingsForm.Show();
                settingsForm.BringToFront();
                settingsForm.Activate();
            });
            menu.Items.Add(T("دليل الإرشادات", "Quick Guide"), null, (_, _) =>
            {
                settingsForm ??= new SettingsForm(settings, SaveSettings, logPath);
                settingsForm.OpenGuide();
            });
            menu.Items.Add(T("التحقق من التحديثات", "Check for Updates"), null, (_, _) =>
            {
                settingsForm ??= new SettingsForm(settings, SaveSettings, logPath);
                settingsForm.OpenAboutAndCheckUpdates();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(T("خروج", "Exit"), null, (_, _) => Application.Exit());
            tray = new NotifyIcon
            {
                Icon = AppIcon.Load(),
                Text = "AeroPilot",
                ContextMenuStrip = menu,
                Visible = settings.KeepInTray,
            };
            tray.DoubleClick += (_, _) =>
            {
                settingsForm ??= new SettingsForm(settings, SaveSettings, logPath);
                settingsForm.Show();
                settingsForm.BringToFront();
                settingsForm.Activate();
            };
            Application.ApplicationExit += (_, _) => { tray.Visible = false; tray.Dispose(); };
        }
        // One approval channel for delete/deep/direct: the capsule
        // prompt in the GUI; headless never prompts — with --yes
        // AutoMode already approved, so reaching here means deny.
        Func<string, Task<bool>> ask = headless is null
            ? question => capsule.AskAsync(question)
            : question =>
            {
                log.Line("headless_approval",
                    $"ask=false granted=False " +
                    $"question_chars={question.Length}");
                return Task.FromResult(false);
            };
        var deep = new DeepAgent(settings, log, ask, arrow);

        CancellationTokenSource? deepCts = null;
        GeminiLiveClient? live = null;
        CancellationTokenSource? liveCts = null;
        // Mic is OFF at startup. Only an explicit mic press starts a
        // session; the gate makes rapid presses / stop-during-connect
        // incapable of leaking a second, always-listening session.
        var micGate = new MicSessionGate();
        // One deep/compound execution at a time. A compound queue
        // holds this for ALL its steps, so step 2 cannot start until
        // step 1 has finished (verified or failed) and its result
        // is logged; a second compound/delegate arriving meanwhile
        // (voice tool call, typed command) waits instead of
        // cancelling or interleaving with the running step.
        var executionGate = new SemaphoreSlim(1, 1);
        var dedupe = new CommandDedupe();

        async Task StopLiveAsync(string reason, bool cancelTask = true)
        {
            if (!micGate.TryBeginStop(out var stopGen))
            {
                if (cancelTask) deepCts?.Cancel();
                capsule.SetListening(false);
                return;
            }
            log.Line("live_stop", reason);
            if (cancelTask) deepCts?.Cancel();
            liveCts?.Cancel();
            var old = live; live = null;
            old?.Stop(); // mic + playback + pending tools, immediately
            var taskStillRunning = !cancelTask && executionGate.CurrentCount == 0;
            capsule.SetListening(false);
            capsule.SetState(
                taskStillRunning ? CapsuleState.Work : CapsuleState.Idle,
                taskStillRunning ? T("راني نخدم", "Working") : T("جاهز", "Ready"));
            try { if (old is not null) await old.DisposeAsync(); }
            finally { micGate.MarkStopped(stopGen); liveCts?.Dispose(); liveCts = null; }
        }

        capsule.StopRequested += async () =>
        {
            if (headless is not null) return; // hotkey on hidden capsule
            coach.Dismiss();
            await StopLiveAsync("stop_button_or_hotkey");
        };

        async Task<bool> ApproveDeleteAsync(DeleteRequest delete,
            string itemName, string? foundLocation = null,
            string? fullPath = null)
        {
            // Auto mode / approval-off is the user's own setting;
            // log which, so "approved" in a safety test is traceable
            // to a prompt, --yes, or the setting — never silent.
            if (settings.AutoMode || !settings.RequireApprovalForDestructive)
            {
                log.Line("delete_approval",
                    $"reached=False reason={(settings.AutoMode ? "auto_mode" : "approval_setting_off")} " +
                    $"item={itemName} path={fullPath ?? "-"}");
                return true;
            }
            var granted = await ask(
                $"Delete {(delete.IsFolder ? "folder" : "file")} " +
                $"\"{itemName}\" ({fullPath ?? foundLocation ?? delete.Location})?" +
                (foundLocation is not null && foundLocation != delete.Location
                    ? $" (not in {delete.Location}; found in {foundLocation})" : ""));
            log.Line("delete_approval",
                $"reached=True granted={granted} item={itemName} " +
                $"path={fullPath ?? "-"}");
            return granted;
        }

        // fullRequest: the WHOLE compound utterance. A clause like
        // «سوي مشروع جديد وزيد مكعب وسميه rocket وكبره» lost the
        // Blockbench context (and rename target) when parsed alone;
        // task policies parse from the full request, the model
        // still gets the clause as its subgoal.
        async Task<string> DeepClauseAsync(string request,
            string? fullRequest = null)
        {
            deepCts?.Cancel();
            deepCts = new CancellationTokenSource();
            capsule.SetState(CapsuleState.Work, T("راني نخدم", "Working"));
            try
            {
                var result = await Task.Run(
                    () => deep.RunAsync(request, deepCts.Token,
                        fullRequest));
                capsule.SetState(CapsuleState.Done, T("خلاص", "Done"));
                capsule.SetStatus(result);
                return result;
            }
            catch (OperationCanceledException)
            {
                capsule.SetState(CapsuleState.Idle, T("جاهز", "Ready"));
                return "Stopped by the user.";
            }
            finally { arrow.HideSoon(700); }
        }

        // One clause of a compound request, or a whole single request:
        // known intents run deterministically, the rest goes deep with
        // that clause as its subgoal. Always awaited by the queue.
        async Task<string> ExecuteClauseAsync(string clause,
            string? fullRequest = null,
            string? fallbackSaveName = null,
            Action<string>? onTyped = null)
        {
            if (FileOps.TryParseDelete(clause) is { } delete)
            {
                // Resolve (logs seen=candidates) BEFORE approval: no
                // prompt for a name that is not there, and the prompt
                // shows the real on-disk name being approved.
                var resolved = DesktopWorkflows.ResolveDelete(delete, log);
                if (resolved.Path is null)
                {
                    log.Line("delete_approval",
                        $"reached=False reason={(resolved.Ambiguous ? "ambiguous" : "not_found")} " +
                        $"candidates={string.Join("|", resolved.Candidates)}");
                    return DesktopWorkflows.DeleteNotFound(delete, resolved);
                }
                if (!await ApproveDeleteAsync(delete, resolved.ItemName,
                        resolved.Location, resolved.Path))
                    return "failed: delete not approved by the user";
                capsule.SetState(CapsuleState.Work, T("راني نخدم", "Working"));
                var deleted = await DesktopWorkflows.DeleteAsync(
                    delete, log, arrow, resolved);
                capsule.SetStatus(deleted);
                return deleted;
            }
            if (FileOps.TryParseCreate(clause) is { } create)
            {
                capsule.SetState(CapsuleState.Work, T("راني نخدم", "Working"));
                var created = await DesktopWorkflows.CreateAsync(create, log, arrow);
                capsule.SetStatus(created);
                return created;
            }
            var route = Router.Decide(clause, settings, typed: true);
            if (route.Kind == RouteKind.FastLocal && route.Command is not null)
            {
                var cmd = route.Command;
                if (cmd.Action == FastAction.CloseWithoutSave)
                    return await DesktopWorkflows.CloseWindowAsync("", true, log, arrow);
                if (cmd.Action == FastAction.CloseApp)
                    return await DesktopWorkflows.CloseWindowAsync(
                        cmd.Argument, false, log, arrow);
                if (cmd.Action == FastAction.OpenFile)
                    return DesktopWorkflows.OpenFile(cmd.Argument, log,
                        folderOnly: cmd.Location == "folder");
                if (cmd.Action == FastAction.SearchWeb)
                    return await DesktopWorkflows.SearchWebAsync(
                        cmd.Argument, cmd.Location, log);
                if (cmd.Action == FastAction.OpenApp)
                    return await DesktopWorkflows.OpenAppAsync(
                        cmd.Argument, cmd.Argument, log);
                if (cmd.Action == FastAction.OpenKnownFolder)
                    return await DesktopWorkflows.OpenKnownFolderAsync(
                        cmd.Argument, log);
                if (cmd.Action == FastAction.Save &&
                    (cmd.Location.Length > 0 || cmd.Argument.Length > 0))
                {
                    var saveName = cmd.Argument.Length > 0
                        ? cmd.Argument
                        : !string.IsNullOrWhiteSpace(fallbackSaveName)
                            ? FileOps.SanitizeName(fallbackSaveName)
                            : "note";
                    if (saveName.Length > 60) saveName = saveName[..60].Trim();
                    if (saveName.Length == 0) saveName = "note";
                    return await SaveAndFormat.SaveAsync(
                        saveName,
                        cmd.Location.Length > 0 ? cmd.Location : "desktop",
                        log,
                        makeUnique: cmd.Argument.Length == 0);
                }
                if (cmd.Action == FastAction.TypeText)
                {
                    // Literal text, direct: TypeFocus into the
                    // foreground editor (or named app), readback
                    // verified. No model round to loop on.
                    var typed = await TypeFocus.TypeAsync(log, arrow,
                        cmd.Argument,
                        targetHint: cmd.Location.Length > 0
                            ? cmd.Location : null,
                        hintRequired: cmd.Location.Length > 0);
                    log.Line("fast_type",
                        $"ok={typed.Ok} verified={typed.Verified} " +
                        $"method={typed.Method} chars={cmd.Argument.Length} " +
                        $"target={PointerTag.Short(typed.Target)}");
                    if (typed.Ok && typed.Verified)
                        onTyped?.Invoke(cmd.Argument);
                    // v63: verified=False is NEVER ok. Live Word
                    // typed into the Blank-document list, readback
                    // failed, and the step still counted as success.
                    return typed.Ok && typed.Verified
                        ? $"done: typed {cmd.Argument.Length} chars " +
                          $"into {typed.Target} (verified=True)"
                        : $"failed: typed into {typed.Target} but " +
                          $"verified=False method={typed.Method} " +
                          (typed.Error.Length > 0 ? typed.Error : "readback did not contain the text");
                }
                if (cmd.Action == FastAction.Stop) { deepCts?.Cancel(); return "done: stopped"; }
                var reason = "";
                var ok = log.Time("fast_local",
                    () => FastExecutor.Execute(cmd, out reason),
                    cmd.Action.ToString());
                return ok ? $"done: {cmd.Action}"
                          : $"failed: {cmd.Action}: {reason}";
            }
            return await DeepClauseAsync(clause, fullRequest);
        }

        /// <summary>Compound queue: ALL clauses strictly
        /// sequentially, in order, without waiting for the next
        /// command. Each step is awaited to completion (verified or
        /// failed) and its compound_step result is logged BEFORE the
        /// next step starts; the whole queue holds executionGate so
        /// no other compound/delegate can interleave or cancel a
        /// running step. A failed/repeat-stopped step is reported in
        /// the summary and the queue then proceeds to the next
        /// clause; only a user stop breaks the queue.</summary>
        async Task<string> ExecuteCompoundAsync(
            IReadOnlyList<string> clauses, string fullRequest)
        {
            if (!executionGate.Wait(0))
            {
                log.Line("compound_wait",
                    $"clauses={clauses.Count} waiting_for_previous");
                await executionGate.WaitAsync();
            }
            try
            {
                var results = new List<string>();
                // v63: Word/Excel writing is ONE office task parsed
                // from the FULL request. Clause-splitting first sent
                // «اكتب عنوان…» to fast_type (typed into the Blank
                // list) and the office workflow never triggered.
                // Open-app clause still runs first; the first
                // office-work clause runs the whole workflow via
                // deep (policyText=fullRequest); later office
                // clauses are already covered; unrelated clauses
                // still run normally.
                var officeTask = OfficeWorkflow.IsOfficeTask(fullRequest);
                var officeWord = OfficeWorkflow.IsWordTask(fullRequest);
                var officeOpened = false;
                var officeDone = false;
                var officeResult = "";
                var lastCompoundTyped = "";
                for (var i = 0; i < clauses.Count; i++)
                {
                    log.Line("compound_step",
                        $"{i + 1}/{clauses.Count} start " +
                        $"clause_chars={clauses[i].Length}");
                    capsule.SetState(CapsuleState.Work, T("راني نخدم", "Working"));
                    string result;
                    var stoppedByUser = false;
                    try
                    {
                        var clauseRoute = Router.Decide(clauses[i],
                            settings, typed: true);
                        var isOpenClause =
                            clauseRoute.Kind == RouteKind.FastLocal &&
                            clauseRoute.Command?.Action ==
                                FastAction.OpenApp;
                        if (officeTask &&
                            OfficeWorkflow.IsOfficeClause(clauses[i]) &&
                            !isOpenClause)
                        {
                            if (!officeDone)
                            {
                                if (!officeOpened)
                                {
                                    var app = officeWord
                                        ? "Word" : "Excel";
                                    log.Line("office_route",
                                        $"stage=open_first app={app}");
                                    await DesktopWorkflows
                                        .OpenAppAsync(app, app, log);
                                    officeOpened = true;
                                }
                                log.Line("office_route",
                                    $"stage=full_request word={officeWord} " +
                                    $"clause={i + 1}/{clauses.Count}");
                                officeResult = await DeepClauseAsync(
                                    fullRequest, fullRequest);
                                officeDone = true;
                                result = officeResult;
                            }
                            else
                            {
                                result = Compound.StepStatus(
                                        officeResult) == "ok"
                                    ? "done: office task already " +
                                      "executed as one workflow " +
                                      "(verified=True)"
                                    : officeResult;
                            }
                        }
                        else
                        {
                            if (officeTask && isOpenClause)
                                officeOpened = true;
                            result = await ExecuteClauseAsync(
                                clauses[i], fullRequest,
                                fallbackSaveName: lastCompoundTyped,
                                onTyped: t => lastCompoundTyped = t);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        result = "Stopped by the user.";
                        stoppedByUser = true;
                    }
                    catch (Exception ex) { result = "failed: " + ex.Message; }
                    results.Add(result);
                    // Result first, next step after: this log line is
                    // the proof step i finished before step i+1 ran.
                    var flat = result.Replace('\n', ' ').Replace('\r', ' ');
                    if (flat.Length > 160) flat = flat[..160];
                    log.Line("compound_step",
                        $"{i + 1}/{clauses.Count} result " +
                        $"status={(stoppedByUser ? "stopped_by_user" : Compound.StepStatus(result))} " +
                        $"result_chars={result.Length} result={flat}");
                    if (stoppedByUser) break;
                }
                capsule.SetState(CapsuleState.Done, T("خلاص", "Done"));
                var summary = string.Join(" ", results);
                capsule.SetStatus(summary);
                return summary;
            }
            finally { executionGate.Release(); }
        }

        async Task<string> Delegate(string request)
        {
            // Compound: queue every clause; deep clauses keep their own
            // subgoal, known clauses never wait for a model round.
            var clauses = Compound.SplitClauses(request);
            if (clauses.Count >= 2)
                return await ExecuteCompoundAsync(clauses, request);
            // Single clause: same gate, so it cannot start (and
            // cancel the deep token) while a compound step is still
            // running; it waits for that queue to finish.
            if (!executionGate.Wait(0))
            {
                log.Line("compound_wait", "single waiting_for_previous");
                await executionGate.WaitAsync();
            }
            try
            {
                if (FileOps.TryParseDelete(request) is { } delete ||
                    FileOps.TryParseCreate(request) is not null)
                    return await ExecuteClauseAsync(request);
                return await DeepClauseAsync(request);
            }
            finally { executionGate.Release(); }
        }

        capsule.MicToggled += async () =>
        {
            if (headless is not null) return; // hotkey on hidden capsule
            // Pressing mic while listening/starting stops recording only;
            // running tasks finish unless the user presses Stop / stop hotkey.
            if (micGate.IsActive) { await StopLiveAsync("mic_pressed_again", cancelTask: false); return; }
            if (!micGate.TryBeginStart(out var generation)) return; // stopping: ignore
            var sessionCts = new CancellationTokenSource();
            liveCts = sessionCts;
            GeminiLiveClient? client = null;
            try
            {
                NativeInput.Unrestricted = () => settings.AutoMode;
                NativeInput.BorrowMouse = () => settings.BorrowMouse;
                var direct = new DirectExecutor(log, arrow, settings, ask, coach);
                client = new GeminiLiveClient(settings, log,
                    request => sessionCts.IsCancellationRequested
                        ? Task.FromResult("Stopped by the user.")
                        : Delegate(request),
                    call => sessionCts.IsCancellationRequested
                        ? Task.FromResult("Stopped by the user.")
                        : Task.Run(() => direct.ExecuteAsync(call)),
                    dedupe);
                client.CancelRunningTask = () => deepCts?.Cancel();
                live = client;
                client.ReplyTextReceived += reply =>
                {
                    // Written reply only in silent mode; otherwise the
                    // spoken reply is enough — no narration in capsule.
                    if (settings.SilentMode) capsule.SetStatus(reply);
                };
                client.TranscriptReceived += heard =>
                {
                    if (!micGate.IsCurrent(generation) || client.IsPlaybackMuted) return;
                    // One lane only: in voice mode the model's tool calls
                    // execute everything (running both typed text twice
                    // and typed whole instructions into documents).
                    // "Stop" stays local so it never waits.
                    var route = Router.Decide(heard, settings);
                    if (route.Kind == RouteKind.FastLocal &&
                        route.Command?.Action == FastAction.Stop)
                        _ = StopLiveAsync("voice_stop");
                };
                await client.StartAsync();
                if (!micGate.MarkStarted(generation))
                {
                    // Stop was pressed while connecting: kill this session,
                    // never resurrect listening.
                    client.Stop();
                    await client.DisposeAsync();
                    return;
                }
                capsule.SetListening(true);
                capsule.SetState(CapsuleState.Listen, T("راني نسمع", "Listening"));
            }
            catch (Exception ex)
            {
                capsule.SetStatus(ex.Message);
                log.Line("live_start_error", ex.Message);
                if (micGate.IsCurrent(generation)) await StopLiveAsync("start_failed");
                else if (client is not null) { client.Stop(); await client.DisposeAsync(); }
            }
        };

        // The typed pipeline, shared verbatim by capsule text and
        // headless --command/--commands: compound queue, fast lane
        // (delete/create/close/stop special-cased as before), else
        // the deep delegate. Returns the outcome text (done:/failed:/
        // deep note) so headless can log it and set the exit code;
        // capsule status/state updates are unchanged in the GUI and
        // harmless no-ops on the never-shown headless capsule.
        async Task<string> ExecuteTypedAsync(string text)
        {
            Journal.Event("TYPED_COMMAND", text);
            if (headless is null && CoachGuide.TryDetect(text) is { } coachIntent)
            {
                capsule.SetState(CapsuleState.Work, T("راني نخدم", "Working"));
                var guided = await coach.RunAsync(coachIntent.Mode, coachIntent.Query);
                capsule.SetState(CapsuleState.Done, T("خلاص", "Done"));
                capsule.SetStatus(guided);
                return guided;
            }
            var textClauses = Compound.SplitClauses(text);
            if (textClauses.Count >= 2)
                return await ExecuteCompoundAsync(textClauses, text);
            // v63: single-clause office writing goes deep (office
            // workflow), never fast_type into a start-screen list.
            if (OfficeWorkflow.IsOfficeTask(text))
            {
                log.Line("office_route", "stage=typed_full_request");
                return await Delegate(text);
            }
            // Typed/headless NEVER routes to LiveConversation: there
            // is no voice session to execute it; deep is the default.
            var route = Router.Decide(text, settings, typed: true);
            log.Line("route", $"{route.Kind} {route.Reason}");
            switch (route.Kind)
            {
                case RouteKind.FastLocal when route.Command is not null:
                    string result;
                    if (route.Command.Action is FastAction.DeleteFile
                            or FastAction.DeleteFolder)
                    {
                        result = await ExecuteClauseAsync(text);
                        capsule.SetStatus(result);
                    }
                    else if (route.Command.Action == FastAction.Stop)
                    {
                        deepCts?.Cancel();
                        result = "done: stopped";
                    }
                    else if (route.Command.Action == FastAction.CloseWithoutSave)
                        result = await DesktopWorkflows.CloseWindowAsync(
                            "", true, log, arrow);
                    else if (route.Command.Action == FastAction.CloseApp)
                        result = await DesktopWorkflows.CloseWindowAsync(
                            route.Command.Argument, false, log, arrow);
                    else if (route.Command.Action == FastAction.OpenFile)
                        result = DesktopWorkflows.OpenFile(
                            route.Command.Argument, log,
                            folderOnly: route.Command.Location == "folder");
                    else if (route.Command.Action == FastAction.SearchWeb)
                        result = await DesktopWorkflows.SearchWebAsync(
                            route.Command.Argument, route.Command.Location, log);
                    else if (route.Command.Action == FastAction.OpenApp)
                        result = await DesktopWorkflows.OpenAppAsync(
                            route.Command.Argument, route.Command.Argument, log);
                    else if (route.Command.Action is FastAction.TypeText
                             or FastAction.OpenKnownFolder
                             || (route.Command.Action == FastAction.Save &&
                                 (route.Command.Location.Length > 0 ||
                                  route.Command.Argument.Length > 0)))
                        result = await ExecuteClauseAsync(text);
                    else if (route.Command.Action is FastAction.CreateFile
                             or FastAction.CreateFolder)
                    {
                        result = await DesktopWorkflows.CreateAsync(
                            new CreateRequest(
                                route.Command.Action == FastAction.CreateFolder,
                                route.Command.Argument, route.Command.Location,
                                route.Command.Content), log, arrow);
                        capsule.SetStatus(result);
                    }
                    else
                    {
                        var reason = "";
                        var ok = log.Time("fast_local",
                            () => FastExecutor.Execute(route.Command, out reason),
                            route.Command.Action.ToString());
                        result = ok ? $"done: {route.Command.Action}"
                                    : $"failed: {route.Command.Action}: {reason}";
                    }
                    capsule.SetState(CapsuleState.Done, T("خلاص", "Done"));
                    return result;
                case RouteKind.DeepAgent:
                    return await Delegate(text);
                default:
                    // Unreachable with typed routing (never Live), kept
                    // honest if the router changes: deep, not a hint.
                    return await Delegate(text);
            }
        }

        capsule.TextSubmitted += async text =>
        {
            // Typed in the capsule: focus returns to the target app
            // before anything executes (capsule also releases on send).
            NativeInput.ActivateLastExternal();
            await ExecuteTypedAsync(text);
        };

        // Headless runner: inline --command(s) first, then the
        // --commands file lines, strictly sequential; a failed
        // command is logged and the rest still run (like the compound
        // queue). Exit 0 only if all succeed.
        async Task<int> RunHeadlessAsync(HeadlessOptions options)
        {
            if (options.Error is not null)
            {
                log.Line("headless_result", $"ok=False error={options.Error}");
                Console.Error.WriteLine("AeroPilot: " + options.Error);
                Console.Error.WriteLine(HeadlessArgs.Usage);
                return 1;
            }
            var commands = new List<string>(options.Commands);
            if (options.CommandsFile is not null)
            {
                try
                {
                    commands.AddRange(HeadlessArgs.ParseCommandLines(
                        await File.ReadAllLinesAsync(options.CommandsFile)));
                }
                catch (Exception ex)
                {
                    log.Line("headless_result",
                        $"ok=False error=commands_file " +
                        $"{ex.GetType().Name}: {ex.Message}");
                    Console.Error.WriteLine(
                        $"AeroPilot: cannot read commands file " +
                        $"\"{options.CommandsFile}\": {ex.Message}");
                    return 1;
                }
            }
            if (commands.Count == 0)
            {
                log.Line("headless_result",
                    "ok=False error=no_commands_in_file");
                Console.Error.WriteLine(
                    "AeroPilot: no commands to run (empty file?)");
                return 1;
            }
            log.Line("headless_approval", options.Yes
                ? "auto=True (--yes)"
                : "ask=false granted=False (no --yes)");
            var passed = 0;
            for (var i = 0; i < commands.Count; i++)
            {
                log.Line("headless_command",
                    $"{i + 1}/{commands.Count} {commands[i]}");
                string result;
                try { result = await ExecuteTypedAsync(commands[i]); }
                catch (Exception ex)
                {
                    result = "failed: " + ex.Message;
                    log.Line("headless_error", ex.ToString());
                }
                var ok = HeadlessArgs.IsSuccess(result);
                if (ok) passed++;
                log.Line("headless_result",
                    $"{i + 1}/{commands.Count} ok={ok} result={result}");
                Console.WriteLine(
                    $"[{i + 1}/{commands.Count}] " +
                    $"{(ok ? "ok" : "FAILED")}: {result}");
            }
            log.Line("headless_summary",
                $"passed={passed} failed={commands.Count - passed} " +
                $"total={commands.Count}");
            Console.WriteLine(
                $"headless: {passed}/{commands.Count} succeeded");
            return passed == commands.Count ? 0 : 1;
        }

        if (headless is null && !settings.OnboardingCompleted)
        {
            capsule.Shown += (_, _) =>
            {
                settingsForm ??= new SettingsForm(settings, SaveSettings, logPath);
                settingsForm.OpenGuide();
            };
        }

        // Daily scheduled task: check every 30 s; missed runs only on open
        // and only when RunMissedOnOpen is on. Runs through the deep lane.
        var firstCheck = true;
        var scheduler = new System.Windows.Forms.Timer { Interval = 30_000 };
        var running = false;
        async void CheckDaily()
        {
            var justOpened = firstCheck; firstCheck = false;
            if (running) return;
            running = true;
            try
            {
                var now = DateTime.Now;
                var due = settings.Tasks
                    .Where(t => t.Due(now, justOpened, settings.RunMissedOnOpen)).ToList();
                if (Policies.DailyDue(settings, now, justOpened))
                {
                    settings.LastDailyTaskRun = now.ToString("yyyy-MM-dd");
                    due.Add(new ScheduledTask { Text = settings.DailyTaskText });
                }
                foreach (var task in due) task.MarkRun(now);
                if (due.Count > 0) SaveSettings();
                foreach (var task in due)
                {
                    log.Line("daily_task", "running scheduled task");
                    await Delegate(task.Text);
                }
            }
            finally { running = false; }
        }
        scheduler.Tick += (_, _) => CheckDaily();
        if (headless is null)
        {
            // GUI only: headless must never run the daily task or
            // SaveSettings (it would persist the approval override).
            scheduler.Start();
            capsule.Shown += (_, _) => CheckDaily();
        }

        if (headless is not null)
        {
            // Capsule/arrow exist because the typed pipeline reuses
            // them, but the capsule is never shown. Creating its
            // handle lets SetState/SetStatus marshal to this thread;
            // the message loop pumps that plus the arrow overlay
            // while the commands run on a background thread.
            var exitCode = 1;
            _ = capsule.Handle;
            var run = Task.Run(
                async () => exitCode = await RunHeadlessAsync(headless));
            _ = run.ContinueWith(_ =>
            {
                try { capsule.BeginInvoke((Action)Application.ExitThread); }
                catch { /* loop already gone */ }
            }, TaskScheduler.Default);
            Application.Run();
            return exitCode;
        }

        Application.Run(capsule);
        return 0;
    }

    // WinExe has no console of its own: attach to the launching
    // terminal so headless results are visible there. Redirected
    // stdout (pipe/file capture) already has a handle — leave it.
    private static void AttachParentConsole()
    {
        try
        {
            var stdout = GetStdHandle(-11); // STD_OUTPUT_HANDLE
            if (stdout != IntPtr.Zero && stdout != new IntPtr(-1)) return;
            if (!AttachConsole(-1)) return; // ATTACH_PARENT_PROCESS
            Console.SetOut(new StreamWriter(
                Console.OpenStandardOutput()) { AutoFlush = true });
            Console.SetError(new StreamWriter(
                Console.OpenStandardError()) { AutoFlush = true });
        }
        catch { /* the log file still has everything */ }
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stdHandle);

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AeroPilot", "settings.json");

    private static AppSettings LoadSettings()
    {
        try
        {
            // User settings in %LocalAppData% win. First run migrates the
            // legacy settings.json beside the exe (previous version folder)
            // instead of resetting the user's edits to defaults.
            var legacy = Path.Combine(AppContext.BaseDirectory, "settings.json");
            if (!File.Exists(SettingsPath) && File.Exists(legacy))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.Copy(legacy, SettingsPath);
            }
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(
                                 File.ReadAllText(SettingsPath)) ?? new AppSettings();
                // v13: old capture defaults (1280/q75) blurred desktop
                // icons; upgrade exactly those values to native/q85.
                CaptureSizing.MigrateLegacyDefaults(loaded);
                return loaded.Normalize();
            }
        }
        catch { /* fall through to defaults */ }
        return new AppSettings().Normalize();
    }
}
