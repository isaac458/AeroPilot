using System.Diagnostics;

namespace AeroPilot.Core;

/// <summary>Stage timing log: every stage reports its ms, so slowness is measured, not guessed.</summary>
public sealed class StageLog
{
    private readonly object _lock = new();
    private readonly string? _path;

    public StageLog(string? path = null) => _path = path;

    public void Line(string stage, string detail = "", long? ms = null)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {stage}" +
                   (ms is null ? "" : $" ms={ms}") +
                   (detail.Length == 0 ? "" : " " + detail);
        lock (_lock)
        {
            Console.WriteLine(line);
            Journal.Raw(line);
            if (_path is not null)
            {
                try { File.AppendAllText(_path, line + Environment.NewLine); }
                catch { /* logging must never crash the agent */ }
            }
        }
    }

    /// <summary>Non-generic overload for Task-returning work (e.g. ConnectAsync),
    /// where T cannot be inferred.</summary>
    public async Task TimeAsync(string stage, Func<Task> work, string detail = "")
    {
        var sw = Stopwatch.StartNew();
        try { await work(); }
        finally { Line(stage, detail, sw.ElapsedMilliseconds); }
    }

    public async Task<T> TimeAsync<T>(string stage, Func<Task<T>> work, string detail = "")
    {
        var sw = Stopwatch.StartNew();
        try { return await work(); }
        finally { Line(stage, detail, sw.ElapsedMilliseconds); }
    }

    public T Time<T>(string stage, Func<T> work, string detail = "")
    {
        var sw = Stopwatch.StartNew();
        try { return work(); }
        finally { Line(stage, detail, sw.ElapsedMilliseconds); }
    }
}
