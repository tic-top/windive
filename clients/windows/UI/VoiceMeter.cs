readonly record struct VoiceMeter(bool Capturing, float Level)
{
    internal static VoiceMeter Sample(bool capturing, double level, bool animationsEnabled)
    {
        if (!capturing) return default;
        if (!animationsEnabled) return new(true, 0.6f);
        return new(true, (float)Math.Min(1, Math.Sqrt(Math.Max(0, level)) * 1.8));
    }
}
