using System.Net.Http;
using System.Text;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Chooses the server and key. The Google key only ever goes to
/// Google; a custom server gets only the key saved for that host.</summary>
public static class ModelClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static string? Custom(AppSettings s) => ModelApi.CleanBase(s.ApiBaseUrl, s.ApiStyle);

    public static string? VisionKey(AppSettings s) => Custom(s) is { } url
        ? CredentialStore.ProxyKey(new Uri(url).Authority)
        : CredentialStore.ApiKey();

    public static HttpRequestMessage Request(AppSettings s, string key, string geminiJson)
    {
        var custom = Custom(s);
        var openai = custom is not null && s.ApiStyle == "openai";
        var request = new HttpRequestMessage(HttpMethod.Post, openai
            ? custom + "/chat/completions"
            : $"{custom ?? ModelApi.Google}/v1beta/models/{s.VisionModel}:generateContent");
        if (openai) request.Headers.Add("Authorization", "Bearer " + key);
        else request.Headers.Add("x-goog-api-key", key);
        request.Content = new StringContent(
            openai ? ModelApi.ToOpenAi(geminiJson, s.VisionModel) : geminiJson,
            Encoding.UTF8, "application/json");
        return request;
    }

    public static string Reply(AppSettings s, string body) =>
        Custom(s) is not null && s.ApiStyle == "openai" ? ModelApi.FromOpenAi(body) : body;

    /// <summary>Live voice speaks the Gemini protocol only: a Gemini-style
    /// server carries it, otherwise it stays on Google.</summary>
    public static (Uri Uri, string Key)? Live(AppSettings s)
    {
        var custom = s.ApiStyle == "gemini" ? Custom(s) : null;
        var key = custom is null ? CredentialStore.ApiKey() : VisionKey(s);
        if (key is null) return null;
        var root = (custom ?? ModelApi.Google).Replace("https://", "wss://").Replace("http://", "ws://");
        return (new Uri(root + "/ws/google.ai.generativelanguage.v1beta.GenerativeService." +
            "BidiGenerateContent?key=" + Uri.EscapeDataString(key)), key);
    }

    private static async Task<(List<string>, List<string>)> ListAsync(string url, string style, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, style == "openai"
            ? url + "/models" : url + "/v1beta/models?pageSize=1000");
        if (style == "openai") request.Headers.Add("Authorization", "Bearer " + key);
        else request.Headers.Add("x-goog-api-key", key);
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return ModelApi.ParseModels(await response.Content.ReadAsStringAsync(), style);
    }

    /// <summary>Models the saved keys can really use, plus an error text.</summary>
    public static async Task<(List<string> Vision, List<string> Live, string Error)> ModelsAsync(AppSettings s)
    {
        var vision = new List<string>();
        var live = new List<string>();
        var errors = new List<string>();
        var custom = Custom(s);
        try
        {
            if (VisionKey(s) is { } key)
            {
                var (v, l) = await ListAsync(custom ?? ModelApi.Google,
                    custom is null ? "gemini" : s.ApiStyle, key);
                vision = v;
                live = l;
            }
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        try
        {
            if (custom is not null && s.ApiStyle == "openai" && CredentialStore.ApiKey() is { } google)
                live = (await ListAsync(ModelApi.Google, "gemini", google)).Item2;
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        return (vision, live, string.Join(" | ", errors));
    }
}
