namespace AeroPilot.Core;

/// <summary>Parsed headless text-mode invocation. Pure data: parsing and
/// outcome classification live here (no IO, no UI) so they are unit
/// tested without a desktop; Program.cs owns execution.</summary>
public sealed record HeadlessOptions(
    IReadOnlyList<string> Commands,
    string? CommandsFile,
    bool Yes,
    string? Error);

/// <summary>
/// Headless text test mode:
///   AeroPilot.exe --command "افتح المفكرة" [--yes]
///   AeroPilot.exe --commands file.txt [--yes]
/// Runs the same typed pipeline as capsule text (compound queue, fast
/// lane, deep delegate) with no capsule shown, logs headless_command /
/// headless_result / headless_summary, exits 0 only if every command
/// succeeded. Approval is never prompted: --yes auto-approves, without
/// it every approval request is denied (ask=false, logged).
/// </summary>
public static class HeadlessArgs
{
    public const string Usage =
        "Usage: AeroPilot.exe --command \"<text>\" [--yes] | " +
        "AeroPilot.exe --commands <file.txt> [--yes]";

    private static bool IsFlag(string arg, string name) =>
        string.Equals(arg, name, StringComparison.OrdinalIgnoreCase) ||
        arg.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase);

    private static string? InlineValue(string arg, string name) =>
        arg.Length > name.Length && arg[name.Length] == '='
            ? arg[(name.Length + 1)..]
            : null;

    private static bool IsKnownFlag(string arg) =>
        IsFlag(arg, "--command") || IsFlag(arg, "--commands") ||
        IsFlag(arg, "--yes");

    /// <summary>Null = no headless flag present, launch the GUI as
    /// before (unknown args alone are ignored, as they always were).
    /// Once any headless flag appears the invocation is headless and
    /// malformed input is an Error (exit 1), never a silent GUI.</summary>
    public static HeadlessOptions? Parse(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0) return null;
        if (!args.Any(IsKnownFlag)) return null;

        var commands = new List<string>();
        string? commandsFile = null;
        var yes = false;
        string? error = null;

        for (var i = 0; i < args.Count && error is null; i++)
        {
            var arg = args[i];
            if (IsFlag(arg, "--yes"))
            {
                if (InlineValue(arg, "--yes") is not null)
                    error = "--yes takes no value";
                else yes = true;
            }
            else if (IsFlag(arg, "--command") || IsFlag(arg, "--commands"))
            {
                var isFile = IsFlag(arg, "--commands");
                var name = isFile ? "--commands" : "--command";
                var value = InlineValue(arg, name);
                if (value is null)
                {
                    // A following known flag is a missing value, not
                    // command text ("--command --yes" is a mistake).
                    if (i + 1 >= args.Count || IsKnownFlag(args[i + 1]))
                        error = $"{name} needs a value";
                    else value = args[++i];
                }
                if (error is not null) break;
                if (string.IsNullOrWhiteSpace(value))
                    error = $"{name} value is empty";
                else if (isFile) commandsFile = value.Trim();
                else commands.Add(value.Trim());
            }
            else error = $"unknown argument \"{arg}\"";
        }

        if (error is null && commands.Count == 0 && commandsFile is null)
            error = "no command given (--command or --commands required)";
        return new HeadlessOptions(commands, commandsFile, yes, error);
    }

    /// <summary>--commands file body: one command per line, blank lines
    /// and #-comment lines skipped, order preserved. A # inside a line
    /// is command text, not a comment.</summary>
    public static IReadOnlyList<string> ParseCommandLines(
        IEnumerable<string>? lines)
    {
        var commands = new List<string>();
        if (lines is null) return commands;
        foreach (var line in lines)
        {
            var text = (line ?? "").Trim();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            commands.Add(text);
        }
        return commands;
    }

    // Outcome text from the typed pipeline: fast/create/delete/close
    // report "done: ..."/"failed: ...", the deep lane reports a change
    // note on success and Stopped/Timed out/failed on failure, and a
    // compound summary joins its clause outcomes — so one failed clause
    // anywhere in the summary fails the whole command.
    private static readonly string[] FailureMarkers =
    {
        "failed:", "stopped", "timed out", "gemini api key",
        "rejected:", "not approved", "save dialog is open",
        "several local files match", "several apps match",
        "may still be open", "still open (dialog",
        "verified=false", // v63: unverified is never ok
        "press ●", // typed hint: nothing was executed
    };

    public static bool IsSuccess(string? result)
    {
        var text = (result ?? "").Trim();
        if (text.Length == 0) return false;
        return !FailureMarkers.Any(m =>
            text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }
}
