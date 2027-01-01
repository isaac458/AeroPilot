using System.Runtime.InteropServices;
using System.Text;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Gemini key in Windows Credential Manager (per-user, DPAPI-backed).
/// Never written to settings.json, never sent back to the settings page.</summary>
public static class CredentialStore
{
    private const string Target = "AeroPilot/GEMINI_API_KEY";
    private static string TargetFor(string providerId) =>
        providerId == "gemini" ? Target : $"AeroPilot/API_KEY_{providerId}";

    /// <summary>The key actually used for voice/vision: Gemini only.
    /// Other providers' keys are stored but never sent to Gemini.</summary>
    public static string? ApiKey() =>
        AppSettings.ApiKeyFromEnvironment() ?? Read(Target);

    public static bool HasKey() => ApiKey() is { Length: > 0 };

    public static bool HasProviderKey(string providerId) =>
        providerId.Length > 0 && Read(TargetFor(providerId)) is { Length: > 0 };

    /// <summary>Detect provider from the key, store under that provider.
    /// Returns the detection so the UI can show it.</summary>
    public static ProviderInfo Save(string key)
    {
        var info = ProviderDetect.Detect(key);
        if (string.IsNullOrWhiteSpace(key)) return info;
        Write(TargetFor(info.Id), key.Trim());
        return info;
    }

    private static bool Write(string target, string key)
    {
        var blob = Encoding.Unicode.GetBytes(key.Trim());
        var cred = new Credential
        {
            Type = 1, // CRED_TYPE_GENERIC
            TargetName = target,
            CredentialBlobSize = blob.Length,
            CredentialBlob = Marshal.AllocHGlobal(blob.Length),
            Persist = 2, // CRED_PERSIST_LOCAL_MACHINE (this user, this PC)
            UserName = "AeroPilot",
        };
        try
        {
            Marshal.Copy(blob, 0, cred.CredentialBlob, blob.Length);
            return CredWrite(ref cred, 0);
        }
        catch { return false; }
        finally { Marshal.FreeHGlobal(cred.CredentialBlob); }
    }

    // One key per host, so changing the address never sends a key elsewhere.
    public static string? ProxyKey(string host) => Read("AeroPilot/PROXY_KEY_" + host);
    public static bool SaveProxyKey(string host, string key) =>
        Write("AeroPilot/PROXY_KEY_" + host, key);
    public static void DeleteProxyKey(string host)
    {
        try { CredDelete("AeroPilot/PROXY_KEY_" + host, 1, 0); } catch { }
    }

    public static bool Delete(string providerId = "gemini")
    {
        try { return CredDelete(TargetFor(providerId), 1, 0); } catch { return false; }
    }

    private static string? Read(string target)
    {
        try
        {
            if (!CredRead(target, 1, 0, out var ptr)) return null;
            try
            {
                var cred = Marshal.PtrToStructure<Credential>(ptr);
                if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize <= 0)
                    return null;
                var bytes = new byte[cred.CredentialBlobSize];
                Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
                var key = Encoding.Unicode.GetString(bytes).Trim('\0', ' ');
                return key.Length > 0 ? key : null;
            }
            finally { CredFree(ptr); }
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
