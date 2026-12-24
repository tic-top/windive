using System.Diagnostics;
using System.Text;

static class DesktopTurn
{
    const string Name = @"Global\OpenSkydive.WindowTests";

    internal static void Run(Action test)
    {
        using var turn = new Mutex(false, Name);
        bool mine;
        long asked = Stopwatch.GetTimestamp();
        try { mine = turn.WaitOne(TimeSpan.FromMinutes(5)); }
        catch (AbandonedMutexException) { mine = true; }
        if (!mine) throw new TimeoutException("Another window test kept the desktop for 5 minutes");
        Console.WriteLine($"TIME desktop wait {Stopwatch.GetElapsedTime(asked).TotalSeconds:F1}s");
        var output = Console.Out;
        Console.SetOut(new StepTimes(output));
        try { test(); }
        finally
        {
            Console.SetOut(output);
            turn.ReleaseMutex();
        }
    }

    sealed class StepTimes(TextWriter output) : TextWriter
    {
        long last = Stopwatch.GetTimestamp();

        public override Encoding Encoding => output.Encoding;
        public override void Write(char value) => output.Write(value);
        public override void WriteLine(string? value)
        {
            long now = Stopwatch.GetTimestamp();
            output.WriteLine($"{value} [{Stopwatch.GetElapsedTime(last, now).TotalSeconds:F1}s]");
            last = now;
        }
    }
}
