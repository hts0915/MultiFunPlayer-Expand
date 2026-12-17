namespace DouyinPlayer.Core.UI;

internal readonly record struct Bucket(double Speed, double Min, double Max);
internal static class Heatmap
{
    // Split a linear segment across every bucket it intersects. The integral of speed remains total travel.
    internal static Bucket[] Build(IReadOnlyList<Keyframe> frames, double duration, int count)
    {
        if (duration <= 0 || count <= 0 || frames.Count == 0) return [];
        double dt = duration / count;
        var bins = new Bucket[count];
        int k = 0;
        for (int i = 0; i < count; i++)
        {
            double start = i * dt, end = (i + 1) * dt;
            while (k + 1 < frames.Count && frames[k + 1].Position <= start) k++;
            double v = ValueAt(start), min = v, max = v, total = 0;
            while (k + 1 < frames.Count && frames[k + 1].Position < end) Add(frames[++k].Value);
            Add(ValueAt(end));
            bins[i] = new(total / dt, min, max);
            void Add(double b) { total += Math.Abs(b - v); min = Math.Min(min, b); max = Math.Max(max, b); v = b; }
        }
        return bins;
        double ValueAt(double t)
        {
            var a = frames[k];
            if (k + 1 == frames.Count || a.Position >= t) return a.Value;
            var b = frames[k + 1];
            return a.Value + (b.Value - a.Value) * (t - a.Position) / (b.Position - a.Position);
        }
    }
}
