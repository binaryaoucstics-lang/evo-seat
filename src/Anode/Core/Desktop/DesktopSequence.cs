using System.Diagnostics;
using System.Text.Json.Nodes;
using Anode.Core.Bridge;

namespace Anode.Core.Desktop;

/// <summary>Each dispatch gets an ordinary layer turn. No input lock spans a wait, observation or the next step.</summary>
internal static class DesktopSequence
{
    internal delegate Task<JsonObject> Dispatch(string op, JsonObject args, CancellationToken cancel);

    internal static async Task<JsonObject> RunAsync(JsonObject args, Dispatch dispatch, Func<bool> stillOpen,
        Func<string?> targetProblem, CancellationToken cancel)
    {
        string window = args.Str("windowId")!;
        var receipts = new JsonArray();
        foreach (var step in args["steps"]!.AsArray().Cast<JsonObject>())
            receipts.Add(new JsonObject { ["index"] = receipts.Count, ["op"] = step.Str("op"), ["status"] = "not_started" });
        var payload = new JsonObject { ["windowId"] = window, ["steps"] = receipts };
        int? uncertainStep = null;
        var total = Stopwatch.StartNew();
        for (int i = 0; i < receipts.Count; i++)
        {
            var receipt = receipts[i]!.AsObject();
            var a = (JsonObject)args["steps"]![i]!.DeepClone();
            string op = a.Str("op")!; a.Remove("op"); a["windowId"] = window;
            var timer = Stopwatch.StartNew();
            bool sent = false;
            try
            {
                cancel.ThrowIfCancellationRequested();
                if (op == "wait_closed")
                {
                    int ms = a.Int("waitMs") ?? 10000;
                    while (stillOpen())
                    {
                        if (timer.ElapsedMilliseconds >= ms) throw new InvalidOperationException("The target window is still open.");
                        await Task.Delay(Math.Min(100, ms), cancel).ConfigureAwait(false);
                    }
                    receipt["status"] = "verified";
                    continue;
                }
                if (op == "wait")
                {
                    var view = Data(await dispatch("desktop.wait", a, cancel).ConfigureAwait(false));
                    if (view.Bool("matched") != true) throw new InvalidOperationException("The wait condition did not match.");
                    receipt["status"] = "verified";
                    continue;
                }
                if (targetProblem() is { } problem) throw new InvalidOperationException(problem);
                if (op == "element")
                {
                    var view = Data(await dispatch("desktop.observe", new() { ["windowId"] = window, ["maxDepth"] = 20,
                        ["maxElements"] = 500 }, cancel).ConfigureAwait(false));
                    if (view.Bool("truncated") != false || view["warnings"] is not JsonArray { Count: 0 })
                        throw new InvalidOperationException("Incomplete control tree; selector uniqueness cannot be verified.");
                    var item = SequenceSelector.Resolve(view["elements"]!.AsArray(), a.Obj("target")!, a.Str("action")!, receipt);
                    if (item.Bool("password") == true) throw new InvalidOperationException("Cannot act on a password control.");
                    if (a.Str("skipIf") is { } condition)
                    {
                        bool? satisfied = condition == "equal" ? EqualValue(item, a) : DesktopWait.ControlState(item, condition);
                        if (satisfied is null) throw new InvalidOperationException("The control did not expose the state required by skipIf.");
                        if (satisfied.Value) { receipt["status"] = "skipped"; continue; }
                    }
                    if (item.Bool("enabled") != true || item["actions"] is not JsonArray offered ||
                        !offered.Any(act => act?.ToString() == a.Str("action")))
                        throw new InvalidOperationException("The control is disabled or does not offer the requested action.");
                    a.Remove("target"); a.Remove("skipIf"); a.Remove("windowId");
                    a["snapshotId"] = view.Str("snapshotId"); a["elementId"] = item.Str("id");
                }
                var nativeOp = op == "element" ? "desktop.element" : "input." + (op == "type" ? "text" : op);
                cancel.ThrowIfCancellationRequested();
                sent = true;
                var response = await dispatch(nativeOp, a, cancel).ConfigureAwait(false);
                if (response.Bool("ok") != true)
                {
                    if (response.Bool("started") == false || response.Str("errorCode") is "layer_focus" or "layer_target"
                        or "stale_lease" or "lease_expired" or "layer_shortcut") sent = false;
                    throw new InvalidOperationException(response.Str("error") ?? "The step failed.");
                }
                receipt["status"] = "acknowledged"; // Sending input alone never proves the application applied it.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                receipt["status"] = sent ? "outcome_unknown" : "not_started";
                if (sent) uncertainStep = i;
                receipt["reason"] = ex.Message;
                // Submit may close the dialog between key-up and the focus readback. It is safe
                // to perform the caller's final read-only check, never to resend the mutation.
                if (sent && !cancel.IsCancellationRequested && i == receipts.Count - 2 && receipts[i+1]!["op"]?.ToString() == "wait_closed")
                    continue;
                payload["completed"] = false; payload["stoppedAt"] = i;
                payload["elapsedMs"] = total.ElapsedMilliseconds;
                string reason = $"Sequence stopped at step {i}: {ex.Message}" + SequenceSelector.CandidateSummary(payload);
                string? review = DescribeReview();
                var failed = JsonLine.Fail(review == null ? reason : reason + " " + review);
                failed["errorCode"] = "sequence_stopped"; failed["progress"] = payload;
                return failed;
            }
            finally { receipt["elapsedMs"] = timer.ElapsedMilliseconds; }
        }
        payload["completed"] = true; payload["elapsedMs"] = total.ElapsedMilliseconds;
        string completed = $"Completed {receipts.Count} steps: " + string.Join(", ", receipts.Select(r => r!["status"]?.ToString()));
        if (receipts.Last()!["op"]?.ToString() == "wait_closed")
            completed = $"Window closure verified at step {receipts.Count - 1}. " + completed;
        payload["summary"] = DescribeReview() ?? completed;
        return JsonLine.Ok(payload);

        // completed describes execution of the requested steps. Application outcomes are separate;
        // keep both pieces of evidence together even for clients which only read structuredContent.
        string? DescribeReview()
        {
            if (uncertainStep is not int index) return null;
            var review = new JsonObject { ["actionStep"] = index, ["action"] = receipts[index]!["op"]!.DeepClone(),
                ["nextAction"] = "verify_application_result_before_retry" };
            payload["review"] = review;
            string prefix = "";
            if (index + 1 < receipts.Count && receipts[index + 1]!["op"]?.ToString() == "wait_closed")
            {
                bool closed = receipts[index + 1]!["status"]?.ToString() == "verified";
                review["closureStep"] = index + 1;
                review["windowClosure"] = closed ? "verified" : "not_verified";
                prefix = closed ? $"Window closure verified at step {index + 1}. " : $"Window closure was not verified at step {index + 1}. ";
            }
            return prefix + $"The effect of step {index} ({receipts[index]!["op"]}) is unconfirmed. Check the application result before retrying; do not repeat the input blindly.";
        }
    }

    private static JsonObject Data(JsonObject reply) => reply.Bool("ok") == true && reply.Obj("result") is { } data
        ? data : throw new InvalidOperationException(reply.Str("error") ?? "No observation was available.");

    private static bool? EqualValue(JsonObject item, JsonObject a)
    {
        if (a.Str("action") == "set_value")
            return item.Bool("valueComplete") == true ? (item.Str("text") ?? "") == a.Str("value") : null;
        if (item.Obj("range")?["value"] is not JsonValue number || !number.TryGetValue<double>(out var actual)) return null;
        return actual == a["number"]!.GetValue<double>();
    }
}
