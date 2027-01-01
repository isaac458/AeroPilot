using System.Diagnostics;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Fast lane execution: direct Win32/process calls, no model, ~1-5 ms.</summary>
public static class FastExecutor
{
    public static bool OpenTarget(string target) =>
        OpenTarget(target, out _);

    /// <summary>Launch with the failure reason kept: headless results
    /// used to say only "failed: OpenApp" with no why. Paint falls
    /// back to the ms-paint: protocol (mspaint.exe is absent on some
    /// Windows installs, the Store Paint registers the protocol).</summary>
    public static bool OpenTarget(string target, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(target))
        { reason = "empty target"; return false; }
        // Settings: bare Process.Start("ms-settings:") is unreliable
        // from a desktop process; explorer.exe protocol launch and
        // SystemSettings.exe direct are the dependable routes.
        var launches = new List<(string File, string Args)>();
        if (target.StartsWith("ms-settings", StringComparison.OrdinalIgnoreCase))
        {
            launches.Add(("explorer.exe", "ms-settings:"));
            launches.Add((Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"ImmersiveControlPanel\SystemSettings.exe"), ""));
            launches.Add(("ms-settings:", ""));
        }
        else if (target.Equals("mspaint", StringComparison.OrdinalIgnoreCase))
        { launches.Add(("mspaint", "")); launches.Add(("ms-paint:", "")); }
        else launches.Add((target, ""));
        foreach (var (file, args) in launches)
        {
            try
            {
                Process.Start(new ProcessStartInfo(file, args)
                    { UseShellExecute = true });
                return true;
            }
            catch (Exception ex) { reason = $"{file} {args}: {ex.Message}"; }
        }
        return false;
    }

    /// <summary>Execute keeping a human reason for failures (and the
    /// target for opens), so typed/headless results explain themselves.</summary>
    public static bool Execute(FastCommand cmd, out string reason)
    {
        reason = cmd.Action == FastAction.OpenApp ? cmd.Argument : "";
        if (cmd.Action == FastAction.OpenApp)
            return OpenTarget(cmd.Argument, out reason);
        var ok = Execute(cmd);
        if (!ok) reason = $"no fast executor for {cmd.Action}";
        return ok;
    }

    public static bool Execute(FastCommand cmd)
    {
        switch (cmd.Action)
        {
            case FastAction.OpenApp: return OpenTarget(cmd.Argument);
            case FastAction.MaximizeWindow: NativeInput.MaximizeForeground(); return true;
            case FastAction.MinimizeWindow: NativeInput.MinimizeForeground(); return true;
            case FastAction.CloseWindow: NativeInput.CloseForeground(); return true;
            case FastAction.VolumeUp: return NativeInput.Press("volumeup");
            case FastAction.VolumeDown: return NativeInput.Press("volumedown");
            case FastAction.VolumeMute: return NativeInput.Press("volumemute");
            case FastAction.ScrollDown: NativeInput.ScrollForeground(-3); return true;
            case FastAction.ScrollUp: NativeInput.ScrollForeground(3); return true;
            case FastAction.NewTab: return NativeInput.Press("ctrl+t");
            case FastAction.NewPage: return NativeInput.Press("ctrl+enter");
            case FastAction.NewDocument: return NativeInput.Press("ctrl+n");
            case FastAction.Back: return NativeInput.Press("alt+left");
            case FastAction.Refresh: return NativeInput.Press("f5");
            case FastAction.Save: return NativeInput.Press("ctrl+s");
            case FastAction.PressKeys: return NativeInput.Press(cmd.Argument);
            case FastAction.Stop: return true; // handled by the host (cancels deep task)
            default: return false;
        }
    }
}
