using System.Text.Json;
using System.Text.Json.Nodes;

namespace AeroPilot.Core;

/// <summary>Custom server (proxy/provider) support: URL rules, model list
/// parsing and the Gemini to OpenAI-compatible translation.</summary>
public static class ModelApi
{
    public const string Google = "https://generativelanguage.googleapis.com";

    /// <summary>https only (plain http just for this PC), no query string.
    /// Null = not usable.</summary>
    public static string? CleanBase(string? url, string style)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme != "https" && !(u.Scheme == "http" && u.IsLoopback)) return null;
        if (u.Query.Length > 0 || u.UserInfo.Length > 0) return null;
        var clean = u.GetLeftPart(UriPartial.Path).TrimEnd('/');
        foreach (var tail in new[] { "/chat/completions", "/models", "/v1beta" })
            if (clean.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
                clean = clean[..^tail.Length];
        if (style == "openai" && u.AbsolutePath == "/") clean += "/v1";
        return clean;
    }

    /// <summary>Preset server for keys whose prefix names the provider.</summary>
    public static string? PresetFor(string providerId) => providerId switch
    {
        "openai" => "https://api.openai.com/v1",
        "openrouter" => "https://openrouter.ai/api/v1",
        "groq" => "https://api.groq.com/openai/v1",
        "xai" => "https://api.x.ai/v1",
        _ => null,
    };

    public static (List<string> Vision, List<string> Live) ParseModels(string json, string style)
    {
        var vision = new List<string>();
        var live = new List<string>();
        using var doc = JsonDocument.Parse(json);
        if (style == "openai")
        {
            if (doc.RootElement.TryGetProperty("data", out var data))
                foreach (var m in data.EnumerateArray())
                    if (m.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } s)
                        vision.Add(s);
        }
        else if (doc.RootElement.TryGetProperty("models", out var models))
            foreach (var m in models.EnumerateArray())
            {
                var name = (m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
                    .Replace("models/", "");
                if (name.Length == 0 ||
                    !m.TryGetProperty("supportedGenerationMethods", out var methods)) continue;
                var list = methods.EnumerateArray().Select(x => x.GetString()).ToList();
                if (list.Contains("generateContent")) vision.Add(name);
                if (list.Contains("bidiGenerateContent")) live.Add(name);
            }
        vision.Sort(StringComparer.OrdinalIgnoreCase);
        live.Sort(StringComparer.OrdinalIgnoreCase);
        return (vision, live);
    }

    /// <summary>Gemini generateContent body to chat/completions.</summary>
    public static string ToOpenAi(string geminiJson, string model)
    {
        var source = JsonNode.Parse(geminiJson)!;
        var content = new JsonArray();
        foreach (var part in source["contents"]![0]!["parts"]!.AsArray())
        {
            if (part!["text"] is { } text)
                content.Add(new JsonObject { ["type"] = "text", ["text"] = text.GetValue<string>() });
            else if (part["inlineData"] is { } image)
                content.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject
                    {
                        ["url"] = $"data:{image["mimeType"]!.GetValue<string>()};base64," +
                                  image["data"]!.GetValue<string>(),
                    },
                });
        }
        return new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
        }.ToJsonString();
    }

    /// <summary>chat/completions reply reshaped like a Gemini reply, so the
    /// agent reads one format. Strips a ```json fence if the model adds one.</summary>
    public static string FromOpenAi(string json)
    {
        var text = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
        text = text.Trim();
        if (text.StartsWith("```"))
        {
            var start = text.IndexOf('\n');
            var end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (start > 0 && end > start) text = text[(start + 1)..end].Trim();
        }
        return new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonObject
                    { ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) },
            }),
        }.ToJsonString();
    }
}

public sealed class ScheduledTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public string Time { get; set; } = "09:00";
    public string Repeat { get; set; } = "daily"; // daily | once
    public bool Enabled { get; set; } = true;
    public string LastRun { get; set; } = ""; // yyyy-MM-dd

    public bool Due(DateTime now, bool justOpened, bool runMissed)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(Text)) return false;
        if (!TimeSpan.TryParse(Time, out var at)) return false;
        if (LastRun == now.ToString("yyyy-MM-dd")) return false;
        // While the app is already running, any check after the scheduled
        // time should dispatch the task. A narrow one-minute window can be
        // missed when the UI thread is busy (e.g. starting/stopping recording).
        if (!justOpened) return now.TimeOfDay >= at;
        // On startup, don't run a task that was missed while the app was
        // closed unless the user explicitly enabled catch-up.
        return now.TimeOfDay >= at && (runMissed || now.TimeOfDay < at.Add(TimeSpan.FromMinutes(1)));
    }

    public void MarkRun(DateTime now)
    {
        LastRun = now.ToString("yyyy-MM-dd");
        if (Repeat == "once") Enabled = false;
    }
}
