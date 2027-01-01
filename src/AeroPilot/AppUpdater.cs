using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AeroPilot.Core;

namespace AeroPilot;

public sealed record UpdateInfo(
    bool Available,
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    string ReleaseNotes,
    string AssetName,
    string DownloadUrl,
    long AssetSize,
    string ChecksumsUrl,
    bool IsInstaller,
    string Error = "");

public sealed record UpdateProgress(
    string Stage, // downloading | verifying | installing | error | done
    int Percent,
    long BytesRead,
    long TotalBytes,
    string Message);

/// <summary>Checks GitHub Releases and performs in-app download,
/// SHA-256 verification, silent upgrade, and automatic restart without
/// sending the user out to a browser.</summary>
public static class AppUpdater
{
    public const string RepoOwner = "isaac458";
    public const string RepoName = "AeroPilot";
    private const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AeroPilot", CurrentVersion));
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    public static string CurrentVersion
    {
        get
        {
            var v = typeof(AppUpdater).Assembly.GetName().Version;
            return v is null ? "1.0.0" : VersionCheck.NormalizeDisplay(v.ToString());
        }
    }

    public static bool IsInstalledBuild =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public static async Task<UpdateInfo> CheckAsync(CancellationToken ct = default)
    {
        var current = CurrentVersion;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return new UpdateInfo(false, current, current, "", "", "", "", 0, "", IsInstalledBuild,
                    $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            var latest = VersionCheck.NormalizeDisplay(tag);
            var wantInstaller = IsInstalledBuild;
            string assetName = "", downloadUrl = "", checksumsUrl = "";
            long assetSize = 0;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                string setupName = "", setupUrl = "", portName = "", portUrl = "";
                long setupSize = 0, portSize = 0;
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    var sz = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    if (name.Equals("AeroPilot-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    { setupName = name; setupUrl = url; setupSize = sz; }
                    else if (name.Equals("AeroPilot-Portable.zip", StringComparison.OrdinalIgnoreCase))
                    { portName = name; portUrl = url; portSize = sz; }
                    else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    { checksumsUrl = url; }
                }

                if (wantInstaller && setupUrl.Length > 0)
                { assetName = setupName; downloadUrl = setupUrl; assetSize = setupSize; }
                else if (portUrl.Length > 0)
                { assetName = portName; downloadUrl = portUrl; assetSize = portSize; wantInstaller = false; }
                else if (setupUrl.Length > 0)
                { assetName = setupName; downloadUrl = setupUrl; assetSize = setupSize; wantInstaller = true; }
            }

            var newer = VersionCheck.IsNewer(current, tag);
            if (newer && string.IsNullOrEmpty(downloadUrl))
                return new UpdateInfo(false, current, latest, tag, notes, "", "", 0, "", wantInstaller,
                    "Release has no compatible Windows package.");

            return new UpdateInfo(newer, current, latest, tag, notes, assetName, downloadUrl,
                assetSize, checksumsUrl, wantInstaller);
        }
        catch (Exception ex)
        {
            return new UpdateInfo(false, current, current, "", "", "", "", 0, "", IsInstalledBuild, ex.Message);
        }
    }

    public static async Task<(bool Ok, string Error)> DownloadAndLaunchInstallAsync(
        UpdateInfo info,
        IProgress<UpdateProgress> progress,
        bool arabic,
        CancellationToken ct = default)
    {
        try
        {
            var stageDir = Path.Combine(Path.GetTempPath(), "AeroPilot-Update",
                string.IsNullOrWhiteSpace(info.TagName) ? "latest" : info.TagName);
            if (Directory.Exists(stageDir))
            {
                try { Directory.Delete(stageDir, true); } catch { /* overwrite below */ }
            }
            Directory.CreateDirectory(stageDir);
            var assetPath = Path.Combine(stageDir, info.AssetName);

            progress.Report(new UpdateProgress("downloading", 0, 0, info.AssetSize,
                arabic ? $"جاري تنزيل الإصدار {info.LatestVersion}..." : $"Downloading v{info.LatestVersion}..."));

            using (var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? info.AssetSize;
                await using var net = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(assetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                var buf = new byte[81920];
                long readTotal = 0;
                var lastPct = -1;
                int n;
                while ((n = await net.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    readTotal += n;
                    var pct = total > 0 ? (int)Math.Clamp(readTotal * 100L / total, 0, 100) : 0;
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        progress.Report(new UpdateProgress("downloading", pct, readTotal, total,
                            arabic ? $"جاري التنزيل... {pct}%" : $"Downloading... {pct}%"));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(info.ChecksumsUrl))
            {
                progress.Report(new UpdateProgress("verifying", 100, info.AssetSize, info.AssetSize,
                    arabic ? "جاري التحقق من سلامة الملف (SHA-256)..." : "Verifying SHA-256 checksum..."));
                var sums = await Http.GetStringAsync(info.ChecksumsUrl, ct);
                var expected = VersionCheck.ExtractSha256(sums, info.AssetName);
                if (expected is not null)
                {
                    await using var fs = File.OpenRead(assetPath);
                    using var sha = SHA256.Create();
                    var actual = Convert.ToHexString(await sha.ComputeHashAsync(fs, ct)).ToLowerInvariant();
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        return (false, arabic ? "فشل التحقق من سلامة الملف (SHA-256 غير مطابق)." : "SHA-256 checksum mismatch.");
                }
            }

            progress.Report(new UpdateProgress("installing", 100, info.AssetSize, info.AssetSize,
                arabic ? "جاري تثبيت التحديث وإعادة تشغيل AeroPilot..." : "Installing update and restarting AeroPilot..."));

            var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "AeroPilot.exe");
            var pid = Environment.ProcessId;
            var scriptPath = Path.Combine(stageDir, "apply-update.ps1");

            var script = info.IsInstaller
                ? $@"$ErrorActionPreference = 'Stop'
$pidToWait = {pid}
while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) {{ Start-Sleep -Milliseconds 250 }}
$p = Start-Process -FilePath '{EscPs(assetPath)}' -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/CLOSEAPPLICATIONS','/NORESTART' -Wait -PassThru
Start-Sleep -Milliseconds 500
Start-Process -FilePath '{EscPs(exePath)}'
Start-Sleep -Seconds 2
Remove-Item -Path '{EscPs(stageDir)}' -Recurse -Force -ErrorAction SilentlyContinue
"
                : $@"$ErrorActionPreference = 'Stop'
$pidToWait = {pid}
while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) {{ Start-Sleep -Milliseconds 250 }}
Start-Sleep -Milliseconds 400
Expand-Archive -Path '{EscPs(assetPath)}' -DestinationPath '{EscPs(appDir)}' -Force
Start-Process -FilePath '{EscPs(exePath)}'
Start-Sleep -Seconds 2
Remove-Item -Path '{EscPs(stageDir)}' -Recurse -Force -ErrorAction SilentlyContinue
";
            await File.WriteAllTextAsync(scriptPath, script, System.Text.Encoding.UTF8, ct);

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return (true, "");
        }
        catch (OperationCanceledException)
        {
            return (false, arabic ? "تم إلغاء التحديث." : "Update canceled.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string EscPs(string s) => s.Replace("'", "''");
}
