using System.Runtime.InteropServices;
using System.Text.Json;
using AeroPilot.Core;
using Microsoft.Win32;

namespace AeroPilot;

/// <summary>Settings UI is ui/settings.html inside WebView2.</summary>
public sealed class SettingsForm : Form
{
    private readonly AppSettings _s;
    private readonly Action _save;
    private readonly string _logPath;
    private readonly Microsoft.Web.WebView2.WinForms.WebView2 _web = new() { Dock = DockStyle.Fill };
    private bool _maximized;
    private Rectangle _restoreBounds;

    public SettingsForm(AppSettings settings, Action save, string logPath)
    {
        _s = settings; _save = save; _logPath = logPath;
        Text = "AeroPilot";
        Icon = AppIcon.Load();
        ShowInTaskbar = true;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Color.FromArgb(10, 14, 24);
        _web.DefaultBackgroundColor = Color.FromArgb(10, 14, 24);
        Controls.Add(_web);
    }

    protected override async void OnLoad(EventArgs e)
    {
        var k = DeviceDpi / 96f;
        var area = Screen.FromControl(this).WorkingArea;
        var w = Math.Min((int)(1100 * k), area.Width - (int)(48 * k));
        var h = Math.Min((int)(690 * k), area.Height - (int)(48 * k));
        Size = new Size(Math.Max(780, w), Math.Max(520, h));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        base.OnLoad(e);
        ApplyCornerRegion();
        Rim();
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AeroPilot", "webview");
            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.WebMessageReceived += (_, m) => Receive(m.WebMessageAsJson);
            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.Navigate(new Uri(Path.Combine(AppContext.BaseDirectory, "ui", "settings.html")).AbsoluteUri);
        }
        catch (Exception ex) { MessageBox.Show("WebView2: " + ex.Message, "AeroPilot"); Close(); }
    }

    private void ApplyCornerRegion()
    {
        if (!IsHandleCreated) return;
        var old = Region;
        if (_maximized)
        {
            Region = null;
        }
        else
        {
            var d = (int)(36 * DeviceDpi / 96f);
            Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, Width + 1, Height + 1, d, d));
        }
        old?.Dispose();
    }

    private void ToggleMaximize()
    {
        var area = Screen.FromControl(this).WorkingArea;
        if (!_maximized)
        {
            _restoreBounds = Bounds;
            _maximized = true;
            Bounds = area;
        }
        else
        {
            _maximized = false;
            if (_restoreBounds.Width > 300 && _restoreBounds.Height > 200)
                Bounds = _restoreBounds;
        }
        ApplyCornerRegion();
        Rim();
        Push();
    }

    private void Receive(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        switch (root.GetProperty("type").GetString())
        {
            case "ready":
                Push();
                Refresh(false);
                if (_pendingOpenGuide)
                    _pendingOpenGuide = false;
                if (_pendingCheckUpdate)
                {
                    _pendingCheckUpdate = false;
                    _ = CheckUpdatesAsync();
                }
                break;
            case "models_refresh": Refresh(false); break;
            case "proxy_save":
            {
                var style = root.GetProperty("style").GetString() == "openai" ? "openai" : "gemini";
                var url = ModelApi.CleanBase(root.GetProperty("url").GetString(), style);
                var key = root.GetProperty("value").GetString()?.Trim() ?? "";
                if (url is null) { _modelError = "الرابط لازم يبدأ بـ https"; Push(); break; }
                if (key.Length > 0) CredentialStore.SaveProxyKey(new Uri(url).Authority, key);
                _s.ApiBaseUrl = url;
                _s.ApiStyle = style;
                _save();
                Refresh(true);
                break;
            }
            case "proxy_delete":
                if (ModelClient.Custom(_s) is { } old)
                    CredentialStore.DeleteProxyKey(new Uri(old).Authority);
                _s.ApiBaseUrl = "";
                _s.ApiStyle = "gemini";
                _save();
                Refresh(true);
                break;
            case "task_save":
            {
                var task = root.GetProperty("value").Deserialize<ScheduledTask>();
                if (task is null || string.IsNullOrWhiteSpace(task.Text) ||
                    !TimeSpan.TryParse(task.Time, out _)) break;
                if (string.IsNullOrEmpty(task.Id)) task.Id = Guid.NewGuid().ToString("N");
                var at = _s.Tasks.FindIndex(t => t.Id == task.Id);
                if (at < 0) _s.Tasks.Add(task);
                else
                {
                    if (_s.Tasks[at].Time == task.Time &&
                        (!_s.Tasks[at].Enabled || task.Enabled))
                        task.LastRun = _s.Tasks[at].LastRun;
                    else
                        task.LastRun = "";
                    _s.Tasks[at] = task;
                }
                _save();
                Push();
                break;
            }
            case "task_delete":
                _s.Tasks.RemoveAll(t => t.Id == root.GetProperty("value").GetString());
                _save();
                Push();
                break;
            case "close": Hide(); break;
            case "minimize": WindowState = FormWindowState.Minimized; break;
            case "maximize": ToggleMaximize(); break;
            case "drag":
                if (_maximized) break;
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
                break;
            case "apikey_save":
            {
                var key = root.GetProperty("value").GetString()?.Trim() ?? "";
                var info = ProviderDetect.Detect(key);
                if (info.Id != "gemini" && ModelApi.PresetFor(info.Id) is { } preset)
                {
                    CredentialStore.SaveProxyKey(new Uri(preset).Authority, key);
                    _s.ApiBaseUrl = preset;
                    _s.ApiStyle = "openai";
                }
                else
                {
                    CredentialStore.Save(key);
                    if (info.Id == "gemini") { _s.ApiBaseUrl = ""; _s.ApiStyle = "gemini"; }
                }
                _s.Provider = info.Id;
                _save();
                Refresh(true);
                break;
            }
            case "apikey_delete":
                CredentialStore.Delete(_s.Provider.Length > 0 ? _s.Provider : "gemini");
                _s.Provider = "";
                _save();
                Refresh(false);
                break;
            case "log":
                try { Process.Start("explorer.exe", Path.GetDirectoryName(_logPath)!); }
                catch { /* ignore explorer launch failure */ }
                break;
            case "theme_background_pick": PickThemeBackground(); break;
            case "theme_background_clear":
                ThemeCatalog.ResetAppearance(_s);
                _save();
                Rim();
                Push();
                break;
            case "update_check":
                _ = CheckUpdatesAsync();
                break;
            case "update_install":
                _ = InstallUpdateAsync();
                break;
            case "update_cancel":
                _updateCts?.Cancel();
                break;
            case "set":
                var name = root.GetProperty("key").GetString()!;
                var prop = typeof(AppSettings).GetProperty(name);
                if (prop is null) return;
                try { prop.SetValue(_s, root.GetProperty("value").Deserialize(prop.PropertyType)); }
                catch (JsonException) { return; }
                _s.Normalize();
                if (name == "StartWithWindows") Autostart(_s.StartWithWindows);
                _save();
                Rim();
                if (name is "ThemeBackground" or "UiLanguage") Push();
                break;
        }
    }

    private void PickThemeBackground()
    {
        var en = _s.UiLanguage == "en";
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = en ? "Choose a background image" : "اختر صورة خلفية",
            Filter = "Images|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var (ok, pathOrError) = ThemeCatalog.ImportCustomWallpaper(dialog.FileName, en);
        if (!ok)
        {
            MessageBox.Show(pathOrError, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _s.ThemeBackground = "custom";
        _s.CustomThemeBackgroundPath = pathOrError;
        _save();
        Rim();
        Push();
    }

    private List<string> _vision = new(), _live = new();
    private string _modelError = "";
    private UpdateInfo? _updateInfo;
    private string _updateState = "idle"; // idle | checking | available | current | downloading | verifying | installing | error
    private string _updateMsg = "";
    private int _updatePct;
    private long _updateRead, _updateTotal;
    private CancellationTokenSource? _updateCts;
    private string? _pendingSection;
    private bool _pendingCheckUpdate;
    private bool _pendingOpenGuide;

    public void OpenGuide()
    {
        _pendingSection = "about";
        _pendingOpenGuide = true;
        Show();
        BringToFront();
        Activate();
        if (_web.CoreWebView2 is not null)
        {
            Push();
            _pendingSection = null;
            _pendingOpenGuide = false;
        }
    }

    public void OpenAboutAndCheckUpdates()
    {
        _pendingSection = "about";
        _pendingCheckUpdate = true;
        Show();
        BringToFront();
        Activate();
        if (_web.CoreWebView2 is not null)
        {
            Push();
            _pendingSection = null;
            _pendingCheckUpdate = false;
            _ = CheckUpdatesAsync();
        }
    }

    private async Task CheckUpdatesAsync()
    {
        if (_updateState is "checking" or "downloading" or "verifying" or "installing") return;
        _updateState = "checking";
        _updateMsg = "";
        _updatePct = 0;
        Push();
        var info = await AppUpdater.CheckAsync();
        _updateInfo = info;
        if (!string.IsNullOrEmpty(info.Error))
        {
            _updateState = "error";
            _updateMsg = info.Error;
        }
        else if (info.Available)
        {
            _updateState = "available";
            _updateMsg = "";
        }
        else
        {
            _updateState = "current";
            _updateMsg = "";
        }
        Push();
    }

    private async Task InstallUpdateAsync()
    {
        if (_updateInfo is not { Available: true } info) return;
        if (_updateState is "downloading" or "verifying" or "installing") return;
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var arabic = _s.UiLanguage != "en";
        var progress = new Progress<UpdateProgress>(p =>
        {
            if (IsDisposed) return;
            _updateState = p.Stage;
            _updatePct = p.Percent;
            _updateRead = p.BytesRead;
            _updateTotal = p.TotalBytes;
            _updateMsg = p.Message;
            Push();
        });
        var (ok, err) = await AppUpdater.DownloadAndLaunchInstallAsync(info, progress, arabic, _updateCts.Token);
        if (!ok)
        {
            _updateState = "error";
            _updateMsg = err;
            Push();
            return;
        }
        _updateState = "installing";
        _updatePct = 100;
        _updateMsg = arabic
            ? "جاري تثبيت التحديث وإعادة تشغيل AeroPilot..."
            : "Installing update and restarting AeroPilot...";
        Push();
        await Task.Delay(500);
        Application.Exit();
    }

    private async void Refresh(bool pick)
    {
        var (vision, live, error) = await ModelClient.ModelsAsync(_s);
        _vision = vision; _live = live; _modelError = error;
        static string? Choose(List<string> list, params string[] wanted) => wanted
            .Select(w => list.Where(m => m.Contains(w, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m).FirstOrDefault())
            .FirstOrDefault(m => m is not null);
        if (pick)
        {
            if (vision.Count > 0 && !vision.Contains(_s.VisionModel))
                _s.VisionModel = Choose(vision, "flash-lite", "flash", "gpt-4o", "vision") ?? _s.VisionModel;
            if (live.Count > 0 && !live.Contains(_s.LiveModel)) _s.LiveModel = live[^1];
            _save();
        }
        Push();
    }

    private void Push()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(_s))!.AsObject();
        node["ThemeBackground"] = ThemeCatalog.ResolveId(_s.ThemeBackground);
        node["_mics"] = System.Text.Json.Nodes.JsonNode.Parse(
            JsonSerializer.Serialize(GeminiLiveClient.MicDevices()));
        node["_apiKeySet"] = CredentialStore.HasKey() ||
            CredentialStore.HasProviderKey(_s.Provider);
        node["_provider"] = _s.Provider;
        node["_providerName"] = _s.Provider switch
        {
            "gemini" => "Google Gemini", "openai" => "OpenAI",
            "anthropic" => "Anthropic Claude", "xai" => "xAI Grok",
            "groq" => "Groq", "openrouter" => "OpenRouter",
            "perplexity" => "Perplexity", "huggingface" => "Hugging Face",
            "unknown" => "Unknown provider", _ => "",
        };
        node["_providerSupported"] = _s.Provider == "gemini" || ModelClient.Custom(_s) is not null;
        node["_visionModels"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(_vision));
        node["_liveModels"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(_live));
        node["_modelError"] = _modelError;
        node["_proxyKeySet"] = ModelClient.Custom(_s) is not null && ModelClient.VisionKey(_s) is not null;
        node["_appVersion"] = AppUpdater.CurrentVersion;
        node["_isInstalled"] = AppUpdater.IsInstalledBuild;
        node["_update"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
        {
            state = _updateState,
            current = AppUpdater.CurrentVersion,
            latest = _updateInfo?.LatestVersion ?? AppUpdater.CurrentVersion,
            tag = _updateInfo?.TagName ?? "",
            notes = _updateInfo?.ReleaseNotes ?? "",
            assetName = _updateInfo?.AssetName ?? "",
            assetSize = _updateInfo?.AssetSize ?? 0,
            isInstaller = _updateInfo?.IsInstaller ?? AppUpdater.IsInstalledBuild,
            percent = _updatePct,
            bytesRead = _updateRead,
            totalBytes = _updateTotal,
            message = _updateMsg,
        }));
        if (_pendingSection is not null)
        {
            node["_openSection"] = _pendingSection;
            _pendingSection = null;
        }
        if (_pendingOpenGuide)
            node["_openGuide"] = true;
        node["_themeBackgroundUrl"] = ThemeCatalog.ResolveBackgroundUri(_s);
        node["_themes"] = System.Text.Json.Nodes.JsonNode.Parse(
            JsonSerializer.Serialize(ThemeCatalog.ToClientList()));
        node["_maximized"] = _maximized;
        try { _web.CoreWebView2?.PostWebMessageAsJson(node.ToJsonString()); }
        catch { /* webview not ready yet; 'ready' message will re-push */ }
    }

    private CapsuleEdge? _edge;

    private void Rim()
    {
        if (!IsHandleCreated) return;
        if (!Visible || _maximized || WindowState == FormWindowState.Minimized) { _edge?.Hide(); return; }
        _edge ??= new CapsuleEdge { Owner = this, TopMost = true };
        if (!_edge.Visible) _edge.Show();
        CaptureExclusion.Apply(_edge.Handle, _s.HideFromCapture);
        _edge.Draw(Bounds, 18 * DeviceDpi / 96f, ThemeCatalog.RimColor(_s));
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); ApplyCornerRegion(); Rim(); Push(); }
    protected override void OnMove(EventArgs e) { base.OnMove(e); Rim(); }
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); ApplyCornerRegion(); Rim(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); Rim(); }

    private static void Autostart(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (on) key?.SetValue("AeroPilot", Application.ExecutablePath);
            else key?.DeleteValue("AeroPilot", false);
        }
        catch { /* registry unavailable */ }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
}
