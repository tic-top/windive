using System.Diagnostics;

static class Steps
{
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static readonly List<(string Name, TimeSpan Elapsed)> finished = [];

    public static CancellationToken Deadline { get; set; }

    public static async Task Run(string name, Func<Task> body)
    {
        var start = clock.Elapsed;
        try { await body(); }
        catch (Exception error) when (error is not StepFailedException)
        {
            var reason = Deadline.IsCancellationRequested ? "the shared deadline expired during this step" : "the step threw";
            throw new StepFailedException($"NativePeer step \"{name}\" failed after {Milliseconds(clock.Elapsed - start)}, " +
                $"{Milliseconds(clock.Elapsed)} since start; {reason}. Finished steps: {Summary()}. " +
                $"Error: {error.GetType().Name}: {error.Message}", error);
        }
        finished.Add((name, clock.Elapsed - start));
    }

    public static string Summary() => finished.Count == 0 ? "none" :
        string.Join(", ", finished.Select(step => $"{step.Name} {Milliseconds(step.Elapsed)}"));

    static string Milliseconds(TimeSpan elapsed) => $"{elapsed.TotalMilliseconds:F0} ms";
}

sealed class StepFailedException(string message, Exception inner) : Exception(message, inner);
