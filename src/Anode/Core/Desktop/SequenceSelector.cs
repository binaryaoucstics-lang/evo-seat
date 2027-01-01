using System.Text.Json.Nodes;
using Anode.Core.Bridge;

namespace Anode.Core.Desktop;

internal static class SequenceSelector
{
    private const int CandidateLimit = 6, LabelLimit = 160;
    private static readonly System.Text.Json.JsonSerializerOptions DisplayJson = new()
    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All) };
    // Prefer a short, stable refinement over e.g. the current folder as a toolbar name.
    private static readonly string[] Fields = ["automationId", "role", "name"];
    private static bool Matches(JsonObject element, JsonObject selector) =>
        selector.All(kv => element.Str(kv.Key) == kv.Value!.GetValue<string>());

    internal static JsonObject Resolve(JsonArray elements, JsonObject selector, string action, JsonObject receipt)
    {
        var matches = elements.OfType<JsonObject>().Where(e => Matches(e, selector)).ToArray();
        if (matches.Length == 1) return matches[0];

        var candidates = new JsonArray();
        receipt["selectorIssue"] = new JsonObject {
            ["code"] = matches.Length == 0 ? "no_match" : "ambiguous",
            ["matchCount"] = matches.Length, ["candidates"] = candidates
        };
        if (matches.Length == 0)
            throw new InvalidOperationException("No control matched this exact target. Observe the current window and update the selector.");

        bool Supports(JsonObject e) => e.Bool("password") != true &&
            e["actions"] is JsonArray offered && offered.Any(a => a?.ToString() == action);
        foreach (var e in matches.OrderByDescending(Supports).Take(CandidateLimit))
        {
            var candidate = new JsonObject { ["supportsAction"] = Supports(e) };
            candidates.Add(candidate);
            if (e.Bool("password") == true) { candidate["protected"] = true; continue; }
            foreach (string key in Fields)
                if (e.Str(key) is { Length: > 0 } label)
                    candidate[key] = label.Length <= LabelLimit ? label : label[..LabelLimit] + "…";
            if (e.Obj("bounds") is { } bounds) candidate["bounds"] = bounds.DeepClone();
            if (Refinement(e, selector, matches) is { } target) candidate["suggestedTarget"] = target;
        }
        string hint = candidates.OfType<JsonObject>().Any(c => c.Obj("suggestedTarget") != null)
            ? "Choose the intended candidate's suggestedTarget. This step sent no input."
            : "The listed candidates have no unique short selector. Observe the window and use the intended control from that snapshot.";
        throw new InvalidOperationException($"The target matched {matches.Length} controls (showing {candidates.Count}). {hint}");
    }

    // The MCP client may show only text. Put usable selectors before the full progress JSON.
    internal static string CandidateSummary(JsonObject progress)
    {
        if (progress.Int("stoppedAt") is not int index || progress["steps"] is not JsonArray steps ||
            (uint)index >= (uint)steps.Count || steps[index]?["selectorIssue"]?["candidates"] is not JsonArray candidates)
            return "";
        var lines = new List<string>();
        foreach (var c in candidates.OfType<JsonObject>())
        {
            if (c.Bool("protected") == true) { lines.Add("  Protected control"); continue; }
            string label = c["name"]?.ToJsonString(DisplayJson) ?? "(unnamed)";
            string hint = c.Obj("suggestedTarget") is { } t ? "target: " + t.ToJsonString(DisplayJson) : "no unique target";
            lines.Add($"  {c.Str("role") ?? "Control"} {label} — {hint}"
                + (c.Bool("supportsAction") == false ? " (action unavailable)" : ""));
        }
        return lines.Count == 0 ? "" : "\n" + string.Join("\n", lines);
    }

    private static JsonObject? Refinement(JsonObject element, JsonObject selector, JsonObject[] matches)
    {
        var missing = Fields.Where(f => !selector.ContainsKey(f) && element.Str(f) is { Length: > 0 and <= LabelLimit }).ToArray();
        // A valid target already uses at least one of the three selector fields. Try the
        // remaining individual fields, then their combination. Check all matches, not just the preview.
        var full = (JsonObject)selector.DeepClone();
        foreach (string field in missing)
        {
            var single = (JsonObject)selector.DeepClone();
            string label = element.Str(field)!;
            single[field] = label;
            full[field] = label;
            if (matches.Count(e => Matches(e, single)) == 1) return single;
        }
        return missing.Length > 1 && matches.Count(e => Matches(e, full)) == 1 ? full : null;
    }
}
