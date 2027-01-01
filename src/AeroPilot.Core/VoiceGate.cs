namespace AeroPilot.Core;

/// <summary>
/// Pure voice-safety gates (no Windows/NAudio types, unit-tested):
/// mic session state machine, half-duplex echo gate, command dedupe.
/// These exist because the Live model hearing its own speaker output
/// created a feedback loop: reply -> mic -> new turn -> same tool again.
/// </summary>

public enum MicSessionState { Off, Starting, On, Stopping }

/// <summary>
/// Mic is OFF at startup and only an explicit press starts it. The
/// generation counter makes start/stop races safe: a StartAsync that
/// completes after Stop was pressed can never resurrect listening,
/// and rapid double-presses can never spawn two live sessions.
/// </summary>
public sealed class MicSessionGate
{
    private readonly object _lock = new();
    private MicSessionState _state = MicSessionState.Off;
    private int _generation;

    public MicSessionState State { get { lock (_lock) return _state; } }
    public bool IsActive => State is MicSessionState.Starting or MicSessionState.On;

    /// <summary>Off -> Starting. False when already active/stopping.</summary>
    public bool TryBeginStart(out int generation)
    {
        lock (_lock)
        {
            generation = _generation;
            if (_state != MicSessionState.Off) return false;
            _state = MicSessionState.Starting;
            generation = ++_generation;
            return true;
        }
    }

    /// <summary>Starting -> On, only for the current generation.</summary>
    public bool MarkStarted(int generation)
    {
        lock (_lock)
        {
            if (_state != MicSessionState.Starting || generation != _generation)
                return false;
            _state = MicSessionState.On;
            return true;
        }
    }

    public bool IsCurrent(int generation)
    {
        lock (_lock)
            return generation == _generation &&
                   _state is MicSessionState.Starting or MicSessionState.On;
    }

    /// <summary>
    /// Any active state -> Stopping, invalidating the in-flight start.
    /// Returns false when already Off/Stopping (stop is idempotent).
    /// Caller must MarkStopped after disposal completes.
    /// </summary>
    public bool TryBeginStop(out int stopGeneration)
    {
        lock (_lock)
        {
            stopGeneration = _generation;
            if (_state is MicSessionState.Off or MicSessionState.Stopping)
                return false;
            _state = MicSessionState.Stopping;
            stopGeneration = ++_generation;
            return true;
        }
    }

    public void MarkStopped(int stopGeneration)
    {
        lock (_lock)
        {
            if (_state == MicSessionState.Stopping && stopGeneration == _generation)
                _state = MicSessionState.Off;
        }
    }
}

/// <summary>
/// Half-duplex gate: while model audio is playing (plus a tail after it
/// ends) mic frames are DROPPED entirely, never ducked-and-sent, so the
/// model can never hear itself. This applies regardless of the echo
/// setting; that setting only lengthens the tail (extra suppression).
/// Playback end is tracked from streamed chunk durations (24 kHz PCM16
/// mono by default) and cross-checked against the playback buffer.
/// </summary>
public sealed class HalfDuplexGate
{
    public static readonly TimeSpan BaseTail = TimeSpan.FromMilliseconds(800);
    public static readonly TimeSpan EchoTail = TimeSpan.FromMilliseconds(1200);

    private readonly object _lock = new();
    private DateTimeOffset _playbackEnd = DateTimeOffset.MinValue;
    private DateTimeOffset _muteUntil = DateTimeOffset.MinValue;

    /// <summary>Extra suppression when the echo setting is on. Turning the
    /// setting off never removes the base 800 ms half-duplex tail.</summary>
    public bool EchoSettingOn { get; set; }
    public TimeSpan Tail => EchoSettingOn ? EchoTail : BaseTail;

    private static TimeSpan Duration(int bytes, int sampleRate) =>
        bytes <= 0 || sampleRate <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(bytes / 2.0 / sampleRate); // PCM16 mono

    /// <summary>A model audio chunk was queued for playback.</summary>
    public void NoteModelAudio(int bytes, DateTimeOffset now, int sampleRate = 24000)
    {
        lock (_lock)
        {
            var start = _playbackEnd > now ? _playbackEnd : now;
            _playbackEnd = start + Duration(bytes, sampleRate);
            var until = _playbackEnd + Tail;
            if (until > _muteUntil) _muteUntil = until;
        }
    }

    /// <summary>Cross-check with bytes still sitting in the speaker buffer.</summary>
    public void NoteBuffered(int bufferedBytes, DateTimeOffset now, int sampleRate = 24000)
    {
        if (bufferedBytes <= 0) return;
        lock (_lock)
        {
            var until = now + Duration(bufferedBytes, sampleRate) + Tail;
            if (until > _muteUntil) _muteUntil = until;
            var end = now + Duration(bufferedBytes, sampleRate);
            if (end > _playbackEnd) _playbackEnd = end;
        }
    }

    public bool IsMuted(DateTimeOffset now)
    {
        lock (_lock) return now < _muteUntil;
    }

    /// <summary>True when this mic frame must be dropped, not sent.</summary>
    public bool ShouldDropMicFrame(DateTimeOffset now, int bufferedBytes = 0)
    {
        NoteBuffered(bufferedBytes, now);
        return IsMuted(now);
    }

    /// <summary>Input transcripts arriving inside the playback window are
    /// the model's own voice coming back through the speakers.</summary>
    public bool ShouldIgnoreTranscript(DateTimeOffset now) => IsMuted(now);

    public void Reset()
    {
        lock (_lock)
        {
            _playbackEnd = DateTimeOffset.MinValue;
            _muteUntil = DateTimeOffset.MinValue;
        }
    }
}

/// <summary>
/// Executes each command once: same normalized transcript or tool call
/// within 10 s, same open_app target within 15 s, and any repeated tool
/// call id, are duplicates. Shared between the transcript fast lane and
/// the model's direct tools so "افتح المفكرة" heard locally AND sent as
/// open_app by the model still opens Notepad exactly once.
/// </summary>
public sealed class CommandDedupe
{
    public static readonly TimeSpan CommandWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan OpenAppWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ToolIdWindow = TimeSpan.FromMinutes(10);

    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _claims = new();
    private readonly Func<DateTimeOffset> _clock;

    public CommandDedupe(Func<DateTimeOffset>? clock = null) =>
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>True = first claim, execute. False = duplicate, skip.</summary>
    public bool TryClaim(string key, TimeSpan window)
    {
        var normalized = FastCommands.Normalize(key ?? "");
        if (normalized.Length == 0) return false;
        lock (_lock)
        {
            var now = _clock();
            Prune(now);
            if (_claims.TryGetValue(normalized, out var expiry) && expiry > now)
                return false;
            _claims[normalized] = now + window;
            return true;
        }
    }

    public bool TryClaimTranscript(string transcript) =>
        !string.IsNullOrWhiteSpace(transcript) &&
        TryClaim("transcript:" + transcript, CommandWindow);

    /// <summary>App identity must already be resolved (المفكرة -> notepad)
    /// so the fast lane and open_app collide on the same key.</summary>
    public bool TryClaimOpenApp(string resolvedTarget) =>
        TryClaim("open:" + resolvedTarget, OpenAppWindow);

    public bool TryClaimToolCall(string? callId, string name, string argsKey)
    {
        // Atomic: check BOTH keys before claiming either, so a duplicate
        // tool call does not burn its call id (a later retry reusing the
        // id after a failure must not be blocked by its own corpse).
        var idKey = string.IsNullOrWhiteSpace(callId)
            ? null : FastCommands.Normalize("toolid:" + callId.Trim());
        var toolKey = FastCommands.Normalize($"tool:{name}:{argsKey}");
        lock (_lock)
        {
            var now = _clock();
            Prune(now);
            if (idKey is not null &&
                _claims.TryGetValue(idKey, out var idExpiry) && idExpiry > now)
                return false;
            if (_claims.TryGetValue(toolKey, out var expiry) && expiry > now)
                return false;
            if (idKey is not null) _claims[idKey] = now + ToolIdWindow;
            _claims[toolKey] = now + CommandWindow;
            return true;
        }
    }

    /// <summary>Shared create claim: the transcript fast lane and the
    /// model's create_file/create_folder collide on the same key, so
    /// «سوي ملف وسميه اسحاق» creates exactly one file, not اسحاق + اسحاق (2).</summary>
    public bool TryClaimCreate(bool isFolder, string location, string name) =>
        TryClaim(FileOps.CreateClaimKey(isFolder, location, name), CommandWindow);

    /// <summary>Release a claim after a FAILED execution so the user/model
    /// can retry immediately. Dedupe exists to stop echo repeats of work
    /// that succeeded — it must never lock out a retry of work that didn't.</summary>
    public void Release(string key)
    {
        lock (_lock) _claims.Remove(FastCommands.Normalize(key ?? ""));
    }

    public void ReleaseToolCall(string? callId, string name, string argsKey)
    {
        if (!string.IsNullOrWhiteSpace(callId))
            Release("toolid:" + callId.Trim());
        Release($"tool:{name}:{argsKey}");
    }

    public void ReleaseCreate(bool isFolder, string location, string name) =>
        Release(FileOps.CreateClaimKey(isFolder, location, name));

    public void ReleaseTranscript(string transcript) =>
        Release("transcript:" + transcript);

    /// <summary>Did this tool/delegate outcome fail? Direct tools report
    /// "done: ..." on verified success and "failed: ..." otherwise; the
    /// deep lane reports Stopped/Timed out/... on failure and a note on
    /// success. Unverified direct results ("opened X but...") also count
    /// as not-done, so a retry is allowed.</summary>
    public static bool IsFailureOutcome(string? outcome, bool isDelegate)
    {
        var text = (outcome ?? "").Trim();
        if (text.Length == 0) return true;
        if (isDelegate)
            return text.StartsWith("Stopped", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("Timed out", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("failed", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("The vision model", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("Gemini API key", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("rejected:", StringComparison.OrdinalIgnoreCase);
        return !text.StartsWith("done", StringComparison.OrdinalIgnoreCase) &&
               !text.StartsWith("open windows", StringComparison.OrdinalIgnoreCase) &&
               !text.StartsWith("no visible windows", StringComparison.OrdinalIgnoreCase) &&
               !text.StartsWith("several local files", StringComparison.OrdinalIgnoreCase) &&
               !text.StartsWith("several apps", StringComparison.OrdinalIgnoreCase) &&
               !text.StartsWith("save dialog is open", StringComparison.OrdinalIgnoreCase);
    }

    private void Prune(DateTimeOffset now)
    {
        if (_claims.Count < 256) return;
        foreach (var key in _claims.Where(kv => kv.Value <= now)
                     .Select(kv => kv.Key).ToList())
            _claims.Remove(key);
    }
}
