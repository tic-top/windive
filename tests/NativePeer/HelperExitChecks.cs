using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

static class HelperExitChecks
{
    public const string Part = "exited-helper";
    const string Silent = "silent";
    const string Failure = "Error: Os { code: 10051, kind: NetworkUnreachable, message: \"A socket operation was attempted to an unreachable network.\" }";

    public static void Exit(string[] args)
    {
        Console.Error.WriteLine("video-stats-v1 {}");
        Console.Error.WriteLine(Failure);
        if (args[1] == Silent)
        {
            File.WriteAllText(args[2], "");
            using var input = Console.OpenStandardInput();
            input.CopyTo(Stream.Null);
            return;
        }
        using var output = Console.OpenStandardOutput();
        output.Write(Convert.FromHexString(args[1]));
        output.Flush();
        Environment.Exit(int.Parse(args[2]));
    }

    public static async Task Run(CancellationToken token)
    {
        await Expect("", 1, "0 of 5", token);
        await Expect("00FF", 3, "2 of 5", token);
        await Expect("0010000000", 4, "0 of 16", token);
        await ExpectSilence(token);
    }

    static async Task Expect(string written, int code, string bytes, CancellationToken token)
    {
        await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, processLauncher: start => Process.Start(Imitate(start, written, code.ToString())))
        {
            Time = new ManualTime()
        };
        peer.PrepareOffer();
        Exception? failure = null;
        try { await peer.StartAsync(_ => throw new InvalidOperationException("An exited helper reached signaling."), token); }
        catch (Exception error) { failure = error; }
        if (failure is not IOException || failure is EndOfStreamException || failure.InnerException is not EndOfStreamException)
            throw new Exception($"Exited helper surfaced as {failure?.GetType().Name}: {failure?.Message}");
        foreach (string expected in new[] { "windive-rtc", $"exit {code}", "offer", bytes, "code: 10051" })
            if (!failure.Message.Contains(expected, StringComparison.Ordinal))
                throw new Exception($"Exited helper error lacks \"{expected}\": {failure.Message}");
        if (failure.Message.Contains("video-stats-v1", StringComparison.Ordinal))
            throw new Exception($"Exited helper error repeats video statistics: {failure.Message}");
    }

    static async Task ExpectSilence(CancellationToken token)
    {
        await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, processLauncher: start => StartSilent(start, token))
        {
            Limits = (0.2, 30)
        };
        peer.PrepareOffer();
        Exception? failure = null;
        try { await peer.Offer.WaitAsync(token); }
        catch (Exception error) { failure = error; }
        if (failure is not TimeoutException)
            throw new Exception($"Silent helper surfaced as {failure?.GetType().Name}: {failure?.Message}");
        foreach (string expected in new[] { "windive-rtc", "timed out while waiting for the offer", "code: 10051" })
            if (!failure.Message.Contains(expected, StringComparison.Ordinal))
                throw new Exception($"Silent helper error lacks \"{expected}\": {failure.Message}");
        if (failure.Message.Contains("video-stats-v1", StringComparison.Ordinal))
            throw new Exception($"Silent helper error repeats video statistics: {failure.Message}");
        try
        {
            await peer.StartAsync(_ => throw new InvalidOperationException("A silent helper reached signaling."), token);
            throw new Exception("A silent helper started.");
        }
        catch (TimeoutException error) when (error == failure) { }
    }

    static Process StartSilent(ProcessStartInfo start, CancellationToken token)
    {
        string written = Path.Combine(Path.GetTempPath(), $"openskydive-silent-helper-{Guid.NewGuid():N}");
        var helper = Process.Start(Imitate(start, Silent, written))!;
        try
        {
            while (!File.Exists(written))
            {
                if (helper.HasExited) throw new IOException($"Silent helper exited with {helper.ExitCode}.");
                token.ThrowIfCancellationRequested();
                Thread.Sleep(5);
            }
        }
        catch
        {
            helper.Kill();
            throw;
        }
        finally { File.Delete(written); }
        return helper;
    }

    static ProcessStartInfo Imitate(ProcessStartInfo start, params string[] arguments)
    {
        string self = Environment.ProcessPath!;
        start.FileName = self;
        start.ArgumentList.Clear();
        if (Path.GetFileNameWithoutExtension(self) == "dotnet") start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add(Part);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return start;
    }
}
