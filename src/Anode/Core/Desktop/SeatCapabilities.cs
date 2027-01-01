using System.Text.Json.Nodes;
using Anode.Core.Capture;
using Anode.Core.Session;

namespace Anode.Core.Desktop;

internal static class SeatCapabilities
{
    // Called by the disposable worker after verifying its desktop.
    public static JsonObject Read(bool probeCapture, bool foreground = false, Rectangle? region = null)
    {
        var display = Display.SeatDisplay.Measure();
        var capture = new JsonObject { ["tested"] = probeCapture, ["available"] = null };
        string? inputWarning = WindowAccess.InputBlockReason();
        if (probeCapture)
        {
            try
            {
                var shot = ScreenCapture.Capture(128, "png", region: region);
                capture["available"] = true;
                capture["sourceWidth"] = shot.SourceWidth;
                capture["sourceHeight"] = shot.SourceHeight;
                if (region.HasValue) capture["pixelSample"] = PixelSample(shot.Bytes);
            }
            catch (Exception ex) { capture["available"] = false; capture["error"] = ex.Message; }
        }
        if (region.HasValue)
            return new JsonObject
            {
                ["version"] = typeof(SeatCapabilities).Assembly.GetName().Version?.ToString(3),
                ["session"] = ChildSession.CurrentSessionId(), ["scope"] = "seat_layer",
                ["admin"] = new JsonObject { ["tool"]="seat_admin", ["defaultElevated"]=false,
                    ["scopes"]=new JsonArray("once","task"), ["maxSteps"]=Authorization.AdminPlan.Limit,
                    ["review"]="automatic_user_dialog", ["operations"]=new JsonArray("verify","program","install") },
                ["touch"] = new JsonObject { ["tool"]="seat_touch", ["maxFingers"]=5, ["maxSyncRegions"]=45, ["maxSimultaneousContacts"]=90, ["syncTimeoutMs"]=3000, ["maxPointsPerFinger"]=128,
                    ["requiresWindowId"]=true, ["deliveryVerified"]=false },
                ["nodeRuntime"] = NodeRuntime(Environment.GetEnvironmentVariable("PATH")), ["capture"] = capture,
                ["supported"] = new JsonArray("owned app launch", "window discovery", "UI Automation", "region screenshots"),
                ["productPixelsVerified"] = false
            };
        if (foreground)
            return new JsonObject
            {
                ["version"] = typeof(SeatCapabilities).Assembly.GetName().Version?.ToString(3),
                ["mode"] = ForegroundHost.Mode, ["session"] = ChildSession.CurrentSessionId(),
                ["screen"] = display.ToJson(), ["capture"] = capture,
                ["input"] = new JsonObject { ["deliveryVerified"] = false, ["knownBlocker"] = inputWarning is not null, ["warning"] = inputWarning },
                ["supported"] = new JsonArray("window discovery", "UI Automation", "control actions", "UI waits",
                    "primary monitor screenshots", "mouse and keyboard", "app launch")
            };
        return new JsonObject
        {
            ["version"] = typeof(SeatCapabilities).Assembly.GetName().Version?.ToString(3),
            ["session"] = ChildSession.CurrentSessionId(), ["workingDirectory"] = Environment.CurrentDirectory,
            ["scope"] = "seat_desktop",
            ["nodeRuntime"] = NodeRuntime(Environment.GetEnvironmentVariable("PATH")),
            ["screen"] = display.ToJson(), ["capture"] = capture,
            ["input"] = new JsonObject { ["deliveryVerified"] = false, ["knownBlocker"] = inputWarning is not null, ["warning"] = inputWarning },
            ["audio"] = Audio.SeatAudio.Availability(),
            ["supported"] = new JsonArray("window discovery", "UI Automation", "control actions", "UI waits", "mouse and keyboard", "command output and jobs",
                "display changes"),
            ["limitations"] = new JsonArray("App accessibility varies; custom canvases need screenshots and input.",
                "Capture availability is a point-in-time probe, not a rendering guarantee.",
                "Secure desktops, UAC and password controls require direct user interaction.",
                "Files, accounts, application singletons and network ports are shared with the parent session.",
                "Virtual gamepads stay inside the seat only when HidHide is installed; `gamepad state` reports it. Execution jobs end when the seat host exits."),
            ["summary"] = $"Seat {ChildSession.CurrentSessionId()}, Anode {typeof(SeatCapabilities).Assembly.GetName().Version?.ToString(3)}, display {display}. "
                + (probeCapture ? $"Capture {(capture["available"]!.GetValue<bool>() ? "available" : "unavailable: " + capture["error"])}. " : "Capture not tested. ")
                + "Window/control inspection, UI waits and command jobs are supported. App accessibility varies; files and ports are shared."
                + (inputWarning is null ? " Input delivery requires an app-specific check." : "\n" + inputWarning)
        };
    }

    internal static JsonObject NodeRuntime(string? path)
    {
        // Resolve only; a read-only capability query must never execute a binary from PATH.
        string? executable = (path ?? "").Split(Path.PathSeparator)
            .Select(directory => directory.Trim().Trim('"'))
            .Where(directory => Path.IsPathFullyQualified(directory) && !directory.StartsWith(@"\\"))
            .Select(directory => Path.Combine(directory, "node.exe")).FirstOrDefault(File.Exists);
        return new JsonObject { ["resolvedOnPath"] = executable is not null, ["executable"] = executable, ["executed"] = false };
    }

    internal static JsonObject PixelSample(byte[] png)
    {
        using var stream = new MemoryStream(png);
        using var image = new Bitmap(stream);
        var counts = new Dictionary<int, int>();
        int samples = 0, chromatic = 0;
        for (int y = 0; y < image.Height; y += Math.Max(1, image.Height / 64))
        for (int x = 0; x < image.Width; x += Math.Max(1, image.Width / 128))
        {
            var pixel = image.GetPixel(x, y);
            int rgb = pixel.ToArgb() & 0xFFFFFF;
            counts[rgb] = counts.GetValueOrDefault(rgb) + 1;
            samples++;
            if (pixel.R != pixel.G || pixel.R != pixel.B) chromatic++;
        }
        return new JsonObject { ["sampled"] = samples, ["distinctRgb"] = counts.Count,
            ["dominantFraction"] = (double)counts.Values.Max() / samples, ["chromaticPixels"] = chromatic };
    }
}
