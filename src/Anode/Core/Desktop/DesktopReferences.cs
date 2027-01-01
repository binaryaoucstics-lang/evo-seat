using System.Text.Json.Nodes;

namespace Anode.Core.Desktop;

/// <summary>Bounded, expiring references; no HWND or UIA object crosses the public tool boundary.</summary>
internal sealed class DesktopReferences
{
    private sealed record Entry<T>(T Value, DateTime Expires);
    private readonly Dictionary<string, Entry<WindowTarget>> _windows = new();
    // A short-lived recovery hint grants no access. Only a fresh scoped enumeration can
    // turn a candidate into an actionable reference; never try to revive a closed handle.
    private readonly Dictionary<string, Entry<string>> _launchHints = new();
    private readonly Dictionary<string, Entry<JsonObject>> _observations = new();
    private readonly Func<DateTime> _now;
    public DesktopReferences(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public string RememberWindow(WindowTarget target, string? launchId = null)
    {
        Prune(_windows, 256);
        string? existing = _windows.FirstOrDefault(pair => pair.Value.Value == target).Key;
        string id = existing ?? "w_" + Guid.NewGuid().ToString("N")[..12];
        _windows[id] = new(target, _now().AddMinutes(10));
        if (launchId != null)
        {
            Prune(_launchHints, 512);
            _launchHints[id] = new(launchId, _now().AddMinutes(30));
        }
        return id;
    }

    public WindowTarget Window(string id)
    {
        var now = _now();
        if (!_windows.TryGetValue(id, out var entry) || entry.Expires <= now)
            throw new InvalidOperationException("Unknown or expired windowId. Call seat_windows again.");
        _windows[id] = entry with { Expires = now.AddMinutes(10) };
        if (_launchHints.TryGetValue(id, out var hint)) _launchHints[id] = hint with { Expires = now.AddMinutes(30) };
        return entry.Value;
    }

    internal string? LaunchForRecovery(string windowId) =>
        _launchHints.TryGetValue(windowId, out var hint) && hint.Expires > _now() ? hint.Value : null;

    public string RememberObservation(WindowTarget target, JsonArray elements)
    {
        Prune(_observations, 16);
        string id = "s_" + Guid.NewGuid().ToString("N");
        _observations[id] = new(new JsonObject { ["target"] = target.ToJson(), ["elements"] = elements.DeepClone() }, _now().AddSeconds(90));
        return id;
    }

    public (WindowTarget Window, JsonObject Element) TakeElement(string snapshotId, string elementId)
    {
        var (window, elements) = TakeElements(snapshotId, [elementId]);
        return (window, elements[0]);
    }

    public (WindowTarget Window, JsonObject[] Elements) TakeElements(string snapshotId, IEnumerable<string> elementIds)
    {
        if (!_observations.Remove(snapshotId, out var snapshot) || snapshot.Expires <= _now())
            throw new InvalidOperationException("Unknown, expired, or already used snapshotId. Inspect the window again before acting.");
        var available = snapshot.Value["elements"]!.AsArray().OfType<JsonObject>();
        var elements = elementIds.Select(id => (JsonObject)(available.FirstOrDefault(value => value["id"]?.GetValue<string>() == id)
            ?? throw new ArgumentException("That elementId does not belong to this observation. Inspect again.")).DeepClone()).ToArray();
        return (WindowTarget.FromJson(snapshot.Value["target"]!.AsObject()), elements);
    }

    public void InvalidateObservations() => _observations.Clear();
    public void Clear() { _windows.Clear(); _launchHints.Clear(); _observations.Clear(); }

    private void Prune<T>(Dictionary<string, Entry<T>> entries, int limit)
    {
        foreach (string key in entries.Where(pair => pair.Value.Expires <= _now()).Select(pair => pair.Key).ToArray()) entries.Remove(key);
        while (entries.Count >= limit) entries.Remove(entries.MinBy(pair => pair.Value.Expires).Key);
    }
}
