using System.Text.Json;

namespace AeroPilot.Core;

/// <summary>Robust parser for deep-model batch replies. Models return
/// wrappers the strict parser rejected in the log: a JSON ARRAY root
/// [ {actions:[...]} ], code fences, single-action objects, actions as a
/// lone object, numbers as strings, alternate field names, missing
/// fields, unquoted keys / bare-word values ({kind:"drag",y:500},
/// shape:circle — the v24 draw log died on exactly this after the
/// shape was already drawn), and truncated JSON. All are
/// accepted/repaired here; truly
/// unusable text returns null so the caller logs batch_parse.</summary>
public static class BatchParser
{
    public static ActionBatch? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var text = json.Trim();
        // Strip code fences.
        if (text.StartsWith("```"))
        {
            var nl = text.IndexOf('\n');
            if (nl > 0) text = text[(nl + 1)..];
            if (text.TrimEnd().EndsWith("```"))
                text = text.TrimEnd()[..^3].TrimEnd();
        }
        var start = text.IndexOfAny(new[] { '{', '[' });
        if (start < 0) return null;
        text = text[start..];

        var quoted = QuoteBare(text);
        foreach (var candidate in new[]
                 { text, quoted, Repair(quoted), Repair(text) })
        {
            if (candidate.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                if (FromElement(doc.RootElement) is { } batch) return batch;
            }
            catch { /* try repaired variant */ }
        }
        return null;
    }

    private static ActionBatch? FromElement(JsonElement root)
    {
        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
            {
                // [ {actions:[...]} ] wrapper, or [ {kind:...}, ... ] actions.
                foreach (var el in root.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.Object &&
                        (el.TryGetProperty("actions", out _) ||
                         el.TryGetProperty("batch", out _) ||
                         el.TryGetProperty("result", out _)))
                        return FromElement(el);
                var actions = root.EnumerateArray()
                    .Select(ParseAction).Where(a => a is not null)
                    .Select(a => a!).ToList();
                return actions.Count > 0
                    ? new ActionBatch(actions, Expectation.None) : null;
            }
            case JsonValueKind.Object:
            {
                foreach (var wrap in new[] { "batch", "result", "data" })
                    if (root.TryGetProperty(wrap, out var inner) &&
                        inner.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        return FromElement(inner);
                if (root.TryGetProperty("actions", out var actionsEl))
                {
                    var list = actionsEl.ValueKind == JsonValueKind.Array
                        ? actionsEl.EnumerateArray().Select(ParseAction)
                            .Where(a => a is not null).Select(a => a!).ToList()
                        : ParseAction(actionsEl) is { } one
                            ? new List<DesktopAction> { one }
                            : new List<DesktopAction>();
                    if (list.Count == 0) return null;
                    return new ActionBatch(list, ParseExpect(root));
                }
                var single = ParseAction(root);
                return single is null ? null
                    : new ActionBatch(new[] { single }, ParseExpect(root));
            }
            default:
                return null;
        }
    }

    private static Expectation ParseExpect(JsonElement root)
    {
        if (!root.TryGetProperty("expect", out var el)) return Expectation.None;
        if (el.ValueKind == JsonValueKind.String)
            return new Expectation("element_present", el.GetString() ?? "");
        if (el.ValueKind != JsonValueKind.Object) return Expectation.None;
        string S(string n) => el.TryGetProperty(n, out var v) &&
            v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return new Expectation(
            S("kind") is { Length: > 0 } k ? k : "none", S("value"));
    }

    private static DesktopAction? ParseAction(JsonElement r)
    {
        if (r.ValueKind != JsonValueKind.Object) return null;
        string S(params string[] names)
        {
            foreach (var n in names)
                if (r.TryGetProperty(n, out var v))
                    return v.ValueKind == JsonValueKind.String
                        ? v.GetString() ?? "" : v.ToString();
            return "";
        }
        int I(params string[] names)
        {
            foreach (var n in names)
                if (r.TryGetProperty(n, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
                    if (v.ValueKind == JsonValueKind.String &&
                        int.TryParse(v.GetString(), out var s)) return s;
                    if (v.ValueKind == JsonValueKind.Number &&
                        v.TryGetDouble(out var d)) return (int)Math.Round(d);
                }
            return 0;
        }
        var kind = S("kind", "action", "type", "tool").Trim().ToLowerInvariant();
        if (kind.Length == 0) return null;
        // Missing fields default (0 / "" / none) instead of rejecting.
        return new DesktopAction(kind, I("x"), I("y"),
            S("text", "name", "value"), S("keys", "key"),
            S("app", "location"), S("effect") is { Length: > 0 } e ? e : "none",
            S("note", "reason"), S("label"),
            I("element_id", "elementId", "id"),
            I("x2", "to_x", "end_x", "x_end"), I("y2", "to_y", "end_y", "y_end"),
            S("shape"));
    }

    /// <summary>Quote unquoted keys and bare-word values:
    /// {kind:"drag",x:500,y:500,shape:circle} becomes valid JSON.
    /// Only outside double-quoted strings, so Arabic note text with
    /// colons/commas is untouched. Numbers and true/false/null stay
    /// bare. A bare value runs to the next , } or ].</summary>
    internal static string QuoteBare(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length + 16);
        var i = 0;
        char prevSignificant = '\0';
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch == '"')
            {
                // Copy the whole string verbatim.
                sb.Append(ch); i++;
                while (i < text.Length)
                {
                    sb.Append(text[i]);
                    if (text[i] == '\\' && i + 1 < text.Length)
                    { sb.Append(text[i + 1]); i += 2; continue; }
                    i++;
                    if (text[i - 1] == '"') break;
                }
                prevSignificant = '"';
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                var j = i;
                while (j < text.Length &&
                       (char.IsLetterOrDigit(text[j]) || text[j] == '_' ||
                        (prevSignificant == ':' &&
                         text[j] is '-' or '.' or '+')))
                    j++;
                var word = text[i..j];
                var k = j;
                while (k < text.Length && char.IsWhiteSpace(text[k])) k++;
                var isKey = k < text.Length && text[k] == ':' &&
                    prevSignificant is '{' or ',';
                var isBareValue = prevSignificant == ':' &&
                    word is not ("true" or "false" or "null");
                if (isKey || isBareValue)
                    sb.Append('"').Append(word).Append('"');
                else
                    sb.Append(word);
                prevSignificant = 'a';
                i = j;
                continue;
            }
            sb.Append(ch);
            if (!char.IsWhiteSpace(ch)) prevSignificant = ch;
            i++;
        }
        return sb.ToString();
    }

    /// <summary>Repair truncated JSON: close an open string, drop a
    /// trailing comma / dangling key, then close open brackets in order.
    /// Only the tail is touched; complete actions survive intact.</summary>
    internal static string Repair(string text)
    {
        var stack = new List<char>();
        var inString = false; var escaped = false;
        foreach (var ch in text)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }
            switch (ch)
            {
                case '"': inString = true; break;
                case '{': case '[': stack.Add(ch); break;
                case '}': case ']':
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    break;
            }
        }
        var repaired = text.TrimEnd();
        if (inString) repaired += "\"";
        repaired = repaired.TrimEnd();
        // Dangling "key": or "key" at the tail (truncated mid-pair).
        var colon = repaired.LastIndexOf(':');
        var comma = repaired.LastIndexOf(',');
        if (repaired.EndsWith(':') && comma > 0)
            repaired = repaired[..comma];
        else if (repaired.EndsWith(','))
            repaired = repaired[..^1];
        else if (colon > comma && repaired[(colon + 1)..].Trim().Length == 0 && comma > 0)
            repaired = repaired[..comma];
        for (var i = stack.Count - 1; i >= 0; i--)
            repaired += stack[i] == '{' ? "}" : "]";
        return repaired;
    }
}
