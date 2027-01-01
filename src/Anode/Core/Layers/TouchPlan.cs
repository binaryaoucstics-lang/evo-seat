using Anode.Core.Bridge;
using System.Text.Json.Nodes;

namespace Anode.Core.Layers;

/// <summary>Complete gestures only. Neither clients nor separate tool calls can carry a held pointer.</summary>
internal sealed record TouchPlan(int Slot, Rectangle Bounds, Point[][] Paths, int DurationMs, int Steps)
{
    internal const int Fingers = 5, MaxRegions = 45, MaxPoints = 128;
    // A full 45 × 2 frame was verified with independent receiver windows.
    // Windows may accept a larger initialization size and still reject a large frame.
    internal const int FrameBudget = 90;
    public int Count => Paths.Length;
    public int FirstId => Slot * Fingers + 1;

    internal static TouchPlan Read(int slot, Rectangle region, JsonObject request)
    {
        if (slot is < 0 or >= MaxRegions || region.Width < 1 || region.Height < 1)
            throw new ArgumentException("Not a usable touch region.");
        if (request["contacts"] is not JsonArray contacts || contacts.Count is < 1 or > Fingers)
            throw new ArgumentException("Supply 1 to 5 simultaneous contacts.");
        var paths = new List<Point[]>();
        foreach (var contact in contacts)
        {
            if (contact?["points"] is not JsonArray pts || pts.Count is < 1 or > MaxPoints)
                throw new ArgumentException("Each touch needs 1 to 128 points.");
            var path = new Point[pts.Count];
            for (int i=0; i<path.Length; i++)
            {
                if (pts[i] is not JsonObject pt || pt.Int("x") is not int x || pt.Int("y") is not int y ||
                    (uint)x >= (uint)region.Width || (uint)y >= (uint)region.Height)
                    throw new ArgumentException("A touch point is outside the leased screenshot.");
                path[i] = new Point(region.X+x, region.Y+y);
            }
            paths.Add(path);
        }
        int longest = paths.Max(p => p.Length);
        int duration = request.Int("durationMs") ?? (longest == 1 ? 65 : Math.Max(300, 25 * longest));
        if (duration is < 40 or > 5000) throw new ArgumentException("Touch duration must be 40–5000 ms.");
        // Preserve every explicit waypoint. Short paths are interpolated to match the longest one.
        int steps = Math.Max(longest - 1, (duration + 24) / 25 - 1);
        var result = new TouchPlan(slot,region,paths.ToArray(),duration,steps);
        for (int s=0; s<=steps; s++)
            for (int a=1; a<result.Count; a++)
                for (int b=0; b<a; b++)
                    if (result.At(a,s) == result.At(b,s))
                        throw new ArgumentException("Contacts must remain distinct throughout a gesture.");
        return result;
    }

    // Integers at (rounded) waypoint times avoid cutting corners on nonintegral interpolation ratios.
    internal Point At(int finger,int step)
    {
        var p=Paths[finger];
        if (p.Length==1 || step<=0) return p[0];
        if (step>=Steps) return p[^1];
        int segments=p.Length-1;
        int Index(int k) => (k*Steps+segments/2)/segments;
        int k=Math.Min(segments-1,step*segments/Steps);
        if (k>0 && Index(k)>step) k--;
        int start=Index(k), end=Index(k+1);
        double t=(double)(step-start)/(end-start);
        return new Point((int)Math.Round(p[k].X+(p[k+1].X-p[k].X)*t),
                         (int)Math.Round(p[k].Y+(p[k+1].Y-p[k].Y)*t));
    }
}
