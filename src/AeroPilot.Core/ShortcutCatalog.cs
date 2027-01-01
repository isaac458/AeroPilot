namespace AeroPilot.Core;

/// <summary>The full Windows shortcut list, by topic. Fetched on demand so it
/// costs no quota until needed. Arrow directions are the real ones.</summary>
public static class ShortcutCatalog
{
    private static readonly Dictionary<string, string> Topics = new()
    {
        ["general"] =
            "ctrl+x cut; ctrl+c or ctrl+insert copy; ctrl+v or shift+insert paste; ctrl+z undo; ctrl+y redo; " +
            "ctrl+a select all; alt+tab switch app; ctrl+alt+tab app switcher stays open; alt+f4 close; " +
            "f2 rename; f3 search files; f4 address list; f5 or ctrl+r refresh; f6 cycle panes; f10 menu bar; " +
            "alt+esc cycle windows; alt+enter properties; alt+space window menu; alt+left back; alt+right forward; " +
            "alt+pageup screen up; alt+pagedown screen down; ctrl+f4 close document; ctrl+left previous word; " +
            "ctrl+right next word; ctrl+up previous paragraph; ctrl+down next paragraph; shift+left/right/up/down select; " +
            "ctrl+shift+left/right select word; ctrl+esc start menu; ctrl+shift+esc task manager; " +
            "ctrl+shift switch keyboard layout; shift+f10 context menu; esc cancel; printscreen copy screen",
        ["windows"] =
            "win start; win+a action center; win+b notification area; win+c cortana; win+shift+c charms; " +
            "win+d show desktop; win+e explorer; win+f feedback hub; win+g game bar; win+alt+b HDR; win+h dictation; " +
            "win+i settings; win+shift+a focus tip; win+k cast; win+l lock; win+m minimize all; " +
            "win+shift+m restore all; win+o lock rotation; win+p projection; win+ctrl+q quick assist; win+r run; " +
            "win+s search; win+shift+s snip; win+t cycle taskbar; win+u accessibility; win+v clipboard history; " +
            "win+shift+v notifications; win+x quick link menu; win+z snap layouts; win+period emoji; " +
            "win+comma peek desktop; win+pause system info; win+ctrl+f find computers; win+space input language; " +
            "win+ctrl+space previous input; win+ctrl+enter narrator; win+plus magnifier; win+slash IME reconversion; " +
            "win+up maximize; win+down restore or minimize; win+left snap left; win+right snap right; " +
            "win+home minimize others; win+shift+up stretch; win+shift+down restore height; " +
            "win+shift+left/right move to other monitor; win+tab task view; win+ctrl+shift+b reset graphics",
        ["taskbar"] =
            "win+1..9 open pinned app N; win+shift+N new instance; win+ctrl+N last window of app N; " +
            "win+alt+N jump list; win+ctrl+shift+N new instance as administrator",
        ["desktops"] =
            "win+tab task view; win+ctrl+d new desktop; win+ctrl+left/right switch desktop; win+ctrl+f4 close desktop",
        ["explorer"] =
            "alt+d address bar; ctrl+e or ctrl+f search; ctrl+n new window; ctrl+w close window; " +
            "ctrl+shift+n new folder; ctrl+shift+e show parent folders; alt+p preview pane; alt+enter properties; " +
            "alt+up parent folder; alt+left previous; alt+right next; backspace is blocked here; right expand; " +
            "left collapse; home top; end bottom; f11 full screen",
        ["dialogs"] =
            "tab next option; shift+tab previous; ctrl+tab next tab; ctrl+shift+tab previous tab; " +
            "ctrl+1..9 tab N; space toggle checkbox; f4 open list; arrows choose radio button; enter confirm; esc cancel",
        ["terminal"] =
            "ctrl+c copy or stop; ctrl+v paste; ctrl+m mark mode; pageup/pagedown scroll page; " +
            "ctrl+up/down scroll line; ctrl+home buffer top or clear left; ctrl+end buffer end or clear right",
    };

    public static string TopicNames => string.Join(", ", Topics.Keys);

    public static string Lookup(string topic) =>
        Topics.TryGetValue(topic.Trim().ToLowerInvariant(), out var keys)
            ? $"done: {topic} shortcuts: {keys}"
            : $"failed: topic must be one of {TopicNames}";
}
