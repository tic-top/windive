#if NATIVE_VIDEO_TEST
using System.Diagnostics;
using System.Drawing;

var sets = new NativeVideo.ParameterSets();
sets.Normalize([0,0,1,7,42,0,0,0,1,8,43,0,0,1,5,44]);
if (sets.Normalize([0,0,1,5,45]).Length != 16) throw new Exception("SPS/PPS");
Console.WriteLine("PASS parameter replay");
if (!OperatingSystem.IsWindows()) return;
foreach (var size in new[] { new Size(640,480), new Size(1600,1000) })
{
    int count = 0;
    var keys = new List<int>();
    var latency = new List<double>();
    long start = Stopwatch.GetTimestamp(), first = 0, last = 0;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await NativeVideo.RunAsync(size, true, () => count >= 60, (data, stamp) =>
        {
            bool sps = false, pps = false;
            for (int index = 3; index < data.Length; index++)
            {
                if (data[index-3] != 0 || data[index-2] != 0 || data[index-1] != 1) continue;
                switch (data[index] & 31)
                {
                    case 7: sps = true; break;
                    case 8: pps = true; break;
                    case 5:
                        if (!sps || !pps) throw new Exception("IDR order");
                        if (!keys.Contains(count)) keys.Add(count);
                        break;
                }
            }
            if (count == 0) Console.WriteLine($"first_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
            if (count == 120) first = stamp;
            if (count >= 120) latency.Add(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
            last = stamp;
            if (++count == 151) NativeVideo.RequestKeyFrame();
            if (count == 420) stop.Cancel();
        }, stop.Token);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested && count == 420) {}
    latency.Sort();
    Console.WriteLine($"{size} count={count} keys={string.Join(',',keys)} fps={299/Stopwatch.GetElapsedTime(first,last).TotalSeconds:F2} ms={latency[149]:F2}/{latency[284]:F2}");
    if (count != 420 || !keys.Any(index => index is >= 151 and <= 160)) throw new Exception("IDR request");
}
#endif
