internal static partial class NativeVideo
{
    public static async Task RunAsync(RealtimeInspection inspection, bool pattern, Func<bool> blue,
        Func<byte[], long, byte[]?, bool> tryPush, CancellationToken token, Action<double>? encoded = null)
    {
        var source = inspection.Source;
        if (pattern && source.DeviceName != null) throw new ArgumentException("Pattern cannot select a display");

        async Task<RealtimeInspection.Picture> Capture(CancellationToken cancellation)
        {
            RealtimeInspection.Picture? picture = null;
            await RunSourceAsync(inspection.Detail, pattern, blue,
                (data, ticks, key, view) => picture = new(data, ticks, key, view),
                cancellation, inspection.DetailSource, encoded: encoded).ConfigureAwait(false);
            return picture ?? throw new IOException("Missing inspection picture");
        }

        inspection.Start(tryPush, Capture, token);
        try
        {
            await RunSourceAsync(inspection.Video, pattern, blue,
                (data, ticks, key, view) => inspection.Ordinary(new(data, ticks, key, view)),
                token, source, inspection.TakeRefresh, inspection.Idle, encoded).ConfigureAwait(false);
        }
        finally { inspection.Stop(); }
    }
}
