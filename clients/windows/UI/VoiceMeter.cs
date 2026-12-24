readonly record struct VoiceMeter(bool Capturing, float Level, float Voice)
{
    internal VoiceMeter(bool capturing, float level) : this(capturing, level, level) { }

    internal static VoiceMeter Sample(bool capturing, double level, bool animationsEnabled)
    {
        if (!capturing) return default;
        float voice = (float)Math.Clamp(level, 0, 1);
        return new(true, animationsEnabled ? voice : 0.6f, voice);
    }
}
