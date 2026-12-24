static class SyntheticVoice
{
    const int Pitch = 250, Rate = 48000, Partials = 12;

    internal static void Fill(short[] samples, double amplitude)
    {
        for (int index = 0; index < samples.Length; index++)
            samples[index] = (short)Enumerable.Range(1, Partials).Sum(partial =>
                amplitude * Math.Pow(partial, -0.7) * Math.Sin(2 * Math.PI * Pitch * partial * index / Rate));
    }
}
