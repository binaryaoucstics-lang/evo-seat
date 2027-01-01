using System.Text.Json.Nodes;
using Anode.Core.Bridge;
using Anode.Core.Desktop;
using Anode.Mcp;

namespace Anode.Cli;

internal static class SequenceChecks
{
    private static void Need(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
    internal static async Task<string> Run()
    {
        var a = J("""{"windowId":"w","steps":[{"op":"element","target":{"name":"Preview"},"action":"toggle","skipIf":"on"},{"op":"wait","role":"Button","state":"enabled"},{"op":"key","keys":"enter"},{"op":"wait_closed","waitMs":0}]}""");
        Need(Tools.ValidateArguments("seat_sequence", a) == null, "valid mixed batch refused");
        var bad = (JsonObject)a.DeepClone(); bad["steps"]![3]!["windowId"] = "other";
        Need(Tools.ValidateArguments("seat_sequence", bad) != null, "late target override not rejected by preflight");
        var view = J("""{"truncated":false,"warnings":[],"snapshotId":"s","elements":[{"id":"e","name":"Preview","toggleState":"On","enabled":true,"actions":["toggle"]}]}""");
        int sends = 0;
        Task<JsonObject> Send(string op, JsonObject args, CancellationToken _)
        {
            if (op == "desktop.observe") return Task.FromResult(JsonLine.Ok(view.DeepClone().AsObject()));
            if (op == "desktop.wait") return Task.FromResult(JsonLine.Ok(new() { ["matched"] = true }));
            Need(op == "input.key", "a satisfied toggle was sent"); sends++; return Task.FromResult(JsonLine.Ok());
        }
        var good = await DesktopSequence.RunAsync(a, Send, () => false, () => null, default);
        Need(good.Obj("result")?["steps"] is JsonArray rs && rs.Select(r => r!["status"]!.ToString())
            .SequenceEqual(new[] { "skipped", "verified", "acknowledged", "verified" }) && sends == 1, "incorrect per-step receipts");
        view["elements"]!.AsArray().Add(view["elements"]![0]!.DeepClone());
        var ambiguous = await DesktopSequence.RunAsync(a, Send, () => true, () => null, default);
        Need(ambiguous.Obj("progress")?.Int("stoppedAt") == 0 && sends == 1, "ambiguous selector was replayed");
        var identical = ambiguous.Obj("progress")!["steps"]![0]!["selectorIssue"]!;
        Need(identical["matchCount"]!.GetValue<int>() == 2 && identical["candidates"]!.AsArray()
            .All(c => c!["suggestedTarget"] == null), "invented a unique target for identical controls");
        await SelectorHints();
        var drag = J("""{"op":"drag","points":[{"x":12,"y":12},{"x":20,"y":15}]}""");
        var batch = new JsonObject { ["windowId"] = "w", ["steps"] = new JsonArray(Enumerable.Range(0, 50).Select(_ => drag.DeepClone()).ToArray()) };
        Need(Tools.ValidateArguments("seat_sequence", batch) == null, "independent drags refused");
        int count = 0;
        Task<JsonObject> Interrupt(string op, JsonObject args, CancellationToken _)
        {
            Need(op == "input.drag" && args.Str("windowId") == "w", "lost input target");
            count++;
            return Task.FromResult(count == 38 ? new JsonObject { ["ok"] = false, ["started"] = true, ["error"] = "focus changed after send" } : JsonLine.Ok());
        }
        var interrupted = (await DesktopSequence.RunAsync(batch, Interrupt, () => true, () => null, default)).Obj("progress")!;
        Need(count == 38 && interrupted.Int("stoppedAt") == 37 && interrupted["steps"]![36]!["status"]!.ToString() == "acknowledged"
            && interrupted["steps"]![37]!["status"]!.ToString() == "outcome_unknown" && interrupted["steps"]![38]!["status"]!.ToString() == "not_started",
            "unknown step was replayed or subsequent input was sent");
        count = 0;
        var blocked = (await DesktopSequence.RunAsync(batch, Interrupt, () => true, () => count == 37 ? "modal" : null, default)).Obj("progress")!;
        Need(count == 37 && blocked["steps"]![37]!["status"]!.ToString() == "not_started", "input reached unexpected modal");
        var close = J("""{"windowId":"w","steps":[{"op":"key","keys":"enter"},{"op":"wait_closed","waitMs":0}]}""");
        int submissions = 0;
        Task<JsonObject> LostAck(string op, JsonObject args, CancellationToken _) {
            submissions++; return Task.FromResult(new JsonObject { ["ok"] = false, ["started"] = true, ["error"] = "focus lost after send" });
        }
        var closing = await DesktopSequence.RunAsync(close, LostAck, () => false, () => null, default);
        Need(submissions == 1 && closing.Obj("result")?["steps"]?[0]?["status"]?.ToString() == "outcome_unknown"
            && closing.Obj("result")?["steps"]?[1]?["status"]?.ToString() == "verified", "dialog closure was retried or falsely acknowledged");
        var closed = closing.Obj("result")!;
        Need(closed.Bool("completed") == true && closed.Obj("review")?.Int("actionStep") == 0
            && closed.Obj("review")?.Int("closureStep") == 1 && closed.Obj("review")?.Str("windowClosure") == "verified"
            && closed.Str("summary")!.Contains("Check the application result"), "closure hid the uncertain input from the batch summary");
        var stillOpen = await DesktopSequence.RunAsync(close, LostAck, () => true, () => null, default);
        Need(stillOpen.Bool("ok") == false && stillOpen.Obj("progress")?.Obj("review")?.Str("windowClosure") == "not_verified"
            && stillOpen.Str("error")!.Contains("effect of step 0") && submissions == 2, "unverified closure lost its outcome or retried");
        Need(good.Obj("result")?.Obj("review") == null, "ordinary successful sequence incorrectly needs review");
        return "mixed steps, preflight, conditional skips, close verification, 37-step checkpoint and ambiguous outcomes";
    }

    private static async Task SelectorHints()
    {
        var request = J("""{"windowId":"w","steps":[{"op":"element","target":{"automationId":"1001"},"action":"set_value","value":"new"}]}""");
        var tree = J("""{"truncated":false,"warnings":[],"snapshotId":"s","elements":[]}""");
        var list = tree["elements"]!.AsArray();
        list.Add(J("""{"role":"ToolBar","name":"Address","automationId":"1001","actions":[]}"""));
        list.Add(J("""{"id":"file","role":"Edit","name":"File name","automationId":"1001","text":"private-value","enabled":true,"actions":["set_value"]}"""));
        // A later (omitted) candidate also has role Edit. The hint must remain unique across all matches.
        for (int i = 0; i < 6; i++) list.Add(J("""{"name":"Address","role":"ToolBar","automationId":"1001"}"""));
        list.Add(J("""{"role":"Edit","name":"another control","automationId":"1001","password":true,"text":"secret"}"""));
        int writes = 0;
        Task<JsonObject> Dispatch(string op, JsonObject args, CancellationToken _)
        {
            if (op == "desktop.observe") return Task.FromResult(JsonLine.Ok(tree.DeepClone().AsObject()));
            Need(op == "desktop.element" && args.Str("elementId") == "file", "hint targeted the wrong element");
            writes++; return Task.FromResult(JsonLine.Ok());
        }
        Task<JsonObject> Run() => DesktopSequence.RunAsync(request, Dispatch, () => true, () => null, default);
        var first = await Run();
        var issue = first.Obj("progress")!["steps"]![0]!["selectorIssue"]!.AsObject();
        var preview = issue["candidates"]!.AsArray();
        var visible = first.Str("error")!;
        Need(visible.Contains("File name") && visible.Contains("target:") && visible.Contains("action unavailable")
            && !visible.Contains("private-value"), "candidate guidance lost in the MCP text view");
        Need(writes == 0 && issue.Str("code") == "ambiguous" && issue.Int("matchCount") == 9 && preview.Count == 6
            && preview[0]!["supportsAction"]!.GetValue<bool>() && !issue.ToJsonString().Contains("private-value"),
            "ambiguity hid alternatives, returned a field value or sent input");
        var step = request["steps"]![0]!.AsObject();
        step["target"] = preview[0]!["suggestedTarget"]!.DeepClone();
        Need((await Run()).Bool("ok") == true && writes == 1, "suggested target was not usable without another discovery call");
        step["target"] = J("""{"automationId":"missing"}""");
        var missing = (await Run()).Obj("progress")!["steps"]![0]!["selectorIssue"]!;
        Need(writes == 1 && missing["code"]?.ToString() == "no_match" && missing["matchCount"]!.GetValue<int>() == 0,
            "no-match diagnostic was indistinguishable from ambiguity");
    }

    internal static async Task<string> Recovery()
    {
        DateTime now = DateTime.UtcNow;
        var refs = new DesktopReferences(() => now);
        WindowTarget main = new(12, 100, 924), dialog = new(24, 100, 924), foreign = new(48, 101, 990);
        string active = refs.RememberWindow(main, "launchA");
        now = now.AddMinutes(9); _ = refs.Window(active);
        now = now.AddMinutes(9); Need(refs.Window(active) == main, "active window aged out during use");
        now = now.AddMinutes(11);
        Need(refs.LaunchForRecovery(active) == "launchA" && refs.LaunchForRecovery("foreign") == null, "lost or guessed recovery launch");
        refs.Clear();
        Need(refs.LaunchForRecovery(active) == null, "recovery hint survived lease release");
        var desktop = new DesktopTools(region: new Rectangle(0, 0, 640, 480), owns: w => w != foreign, windows: () =>
            new JsonObject { ["windows"] = new JsonArray(
                new JsonObject { ["target"] = main.ToJson(), ["title"] = "Document", ["ownerHandle"] = foreign.Handle },
                new JsonObject { ["target"] = dialog.ToJson(), ["title"] = "Confirm", ["ownerHandle"] = main.Handle, ["role"] = "dialog" },
                new JsonObject { ["target"] = foreign.ToJson(), ["title"] = "Private" }) });
        var windows = (await desktop.HandleAsync("desktop.windows", new())).Obj("result")!["windows"]!.AsArray();
        Need(windows.Count == 2 && windows[1]!["ownerWindowId"]!.ToString() == windows[0]!["windowId"]!.ToString()
            && windows[0]!["ownerWindowId"] == null && !windows.ToJsonString().Contains("ownerHandle"), "unscoped owner reference");
        return "active references survive idle TTL refresh; modal owner resolved only inside the lease";
    }

    // Opt-in integration fixture: only UIA of this process's own window in a verified child seat.
    internal static async Task LiveForm(WindowTarget target)
    {
        var desktop = new DesktopTools(owns: w => w == target, windows: () => new JsonObject { ["windows"] = new JsonArray(
            new JsonObject { ["target"] = target.ToJson() }) });
        var list = (await desktop.HandleAsync("desktop.windows", new())).Obj("result")!;
        var form = J("""
            {"steps":[
              {"op":"element","target":{"automationId":"DraftNote"},"action":"set_value","value":"Initial draft","skipIf":"equal"},
              {"op":"element","target":{"automationId":"DraftNote"},"action":"set_value","value":"fixture changed","skipIf":"equal"},
              {"op":"element","target":{"automationId":"Preview"},"action":"toggle","skipIf":"on"},
              {"op":"element","target":{"automationId":"Preview"},"action":"toggle","skipIf":"on"},
              {"op":"element","target":{"automationId":"Prepare"},"action":"invoke"},
              {"op":"wait","automationId":"ApplyNote","state":"enabled","waitMs":5000},
              {"op":"element","target":{"automationId":"ApplyNote"},"action":"invoke"},
              {"op":"wait","automationId":"Result","textContains":"Applied: fixture changed","waitMs":5000}
            ]}
            """);
        form["windowId"] = list["windows"]![0]!["windowId"]!.DeepClone();
        Need(Tools.ValidateArguments("seat_sequence", form) == null, "fixture schema mismatch");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var result = await DesktopSequence.RunAsync(form, desktop.HandleAsync, () => WindowAccess.StillOpen(target),
            () => WindowAccess.Verify(target) == new IntPtr(target.Handle) ? null : "fixture changed", deadline.Token);
        if (result.Obj("result")?["steps"] is not JsonArray steps) throw new InvalidOperationException(result.Str("error"));
        Need(steps[0]!["status"]!.ToString() == "skipped" && steps[3]!["status"]!.ToString() == "skipped"
            && steps[7]!["status"]!.ToString() == "verified", "fixture receipts mismatch");
    }
}
