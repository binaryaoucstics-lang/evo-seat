using System.Text.Json.Nodes;
using Anode.Core.Bridge;

namespace Anode.Mcp;

internal static partial class Tools
{
    // Derive the wire contract from the individual tools; the batch never accepts a nested
    // window, snapshot, arbitrary tool name, lease metadata or an unvalidated late step.
    static Tools()
    {
        JsonObject Fields(string name, params string[] remove)
        {
            var s = (JsonObject)All.First(t => t.Name == name).Schema.DeepClone();
            foreach (var key in remove)
            {
                s["properties"]!.AsObject().Remove(key);
                if (s["required"] is JsonArray required)
                    foreach (var node in required.Where(n => n?.ToString() == key).ToArray()) required.Remove(node);
            }
            return s;
        }
        var selector = Schema(("automationId", "string", "Exact automation ID.", false),
            ("role", "string", "Exact accessible role.", false), ("name", "string", "Exact accessible name.", false));
        var choices = new JsonArray();
        foreach (string op in new[] { "click", "key", "type", "drag", "element", "wait", "wait_closed" })
        {
            var s = op switch
            {
                "element" => Fields("seat_element", "snapshotId", "elementId", "values"),
                "wait_closed" => Schema(("waitMs", "integer", "Wait for this exact window to close; default 10000 ms.", false)).Bounded("waitMs", 0, 30000),
                _ => Fields("seat_" + op, "windowId")
            };
            var props = s["properties"]!.AsObject();
            if (op == "drag" && s["oneOf"] is JsonArray branches)
            {
                // The sequence variant already declares its closed fields (including op).
                // Enforce shape via requirements and the same runtime DragPath validator.
                s["oneOf"] = new JsonArray(branches.Select(branch => (JsonNode)new JsonObject
                    { ["required"] = branch!["required"]!.DeepClone() }).ToArray());
            }
            var required = s["required"] as JsonArray;
            if (required is null) s["required"] = required = new();
            props["op"] = Property("string", "Step kind."); s.OneOf("op", op); required.Add("op");
            if (op == "click") { required.Add("x"); required.Add("y"); }
            if (op == "element")
            {
                s.OneOf("action", "invoke", "select", "toggle", "expand", "collapse", "set_value", "set_range", "focus", "scroll_into_view", "scroll");
                props["target"] = selector.DeepClone(); required.Add("target");
                props["skipIf"] = Property("string", "Skip only if this same unique control already has the stated condition.");
                s.OneOf("skipIf", "on", "off", "selected", "unselected", "equal");
            }
            choices.Add(s);
        }
        var steps = All.First(t => t.Name == "seat_sequence").Schema["properties"]!["steps"]!;
        steps["minItems"] = 1; steps["maxItems"] = 64; steps["items"] = new JsonObject { ["anyOf"] = choices };
    }

    private static string? SequenceProblem(JsonObject args)
    {
        if (args.Str("windowId") is not { Length: > 0 and <= 128 }) return "Provide a windowId from this lease.";
        var steps = args["steps"]!.AsArray();
        for (int i = 0; i < steps.Count; i++)
        {
            var a = (JsonObject)steps[i]!.DeepClone();
            var op = a.Str("op")!; a.Remove("op");
            if (op == "wait_closed")
            {
                if (i != steps.Count - 1) return $"steps[{i}]: wait_closed must be last.";
                continue;
            }
            if (op == "element")
            {
                if (a.Obj("target") is not { Count: > 0 } target || target.Any(p => p.Value!.ToString().Length is 0 or > 1000))
                    return $"steps[{i}]: provide a nonempty exact control selector.";
                if (a.Str("skipIf") == "equal" && a.Str("action") is not ("set_value" or "set_range"))
                    return $"steps[{i}]: equal requires set_value or set_range.";
                a.Remove("target"); a.Remove("skipIf"); a["snapshotId"] = "fresh"; a["elementId"] = "matched";
            }
            else a["windowId"] = args.Str("windowId");
            if (ValidateArguments("seat_" + op, a) is { } error) return $"steps[{i}]: {error}";
        }
        return null;
    }
}
