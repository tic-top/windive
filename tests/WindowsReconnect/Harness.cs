using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

sealed partial class SessionController
{
    internal void UseSound(Action<ApplicationCore.VoiceSound> play) => sound = play;
    internal ulong LinkGeneration => link?.Generation ?? 0;
    internal bool Linked => link != null;
    internal TaskLedger? Ledger => ledger;
    internal JsonObject HistoryFields => history.SessionFields();
    internal void ClearHistory() => ClearPrompts("");
    internal string Report => diagnostics.Report(new(), new(), [], DateTimeOffset.UnixEpoch);
    internal void Bind(string id) => SessionID = link!.Session = id;

    internal void AgeVideo(TimeSpan age) => videoStarted -= (long)(age.TotalSeconds * Stopwatch.Frequency);

    internal void DeliverFrame()
    {
        if (link == null) return;
        Interlocked.Exchange(ref lastFrame, Stopwatch.GetTimestamp());
        StartTask();
    }

    internal long ShowFrame()
    {
        if (inspection == null)
        {
            inspection = new RealtimeInspection(frame, Bounds, null, Stopwatch.GetTimestamp);
            inspection.Start((_, _, _) => true, _ => throw new InvalidOperationException("Unexpected capture"), default);
        }
        Thread.Sleep(2);
        long stamp = Stopwatch.GetTimestamp(), milliseconds = RealtimeInspection.CaptureTime(stamp).Milliseconds;
        if (!inspection.Ordinary(new([1], stamp, true)) ||
            !AcceptDisplayFrame(inspection, commands!.FrameGeneration, stamp, milliseconds, frame))
            throw new InvalidOperationException("Frame refused");
        return milliseconds;
    }

    internal void ShowRequestedFrame()
    {
        if (inspection?.TakeRefresh() == true) ShowFrame();
    }

    internal void UseHeldInput(Desktop.HeldInput held) =>
        typeof(CommandRunner).GetField("held", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runner, held);
}

sealed class Loop : SynchronizationContext
{
    readonly ConcurrentQueue<Action> work = new();
    internal Action? AfterWork;
    public override void Post(SendOrPostCallback callback, object? state) => work.Enqueue(() => callback(state));
    public override void Send(SendOrPostCallback callback, object? state) => callback(state);
    internal void Enqueue(Action action) => work.Enqueue(action);

    internal void Pump(Func<bool>? until = null, int milliseconds = 2000)
    {
        if (until == null)
        {
            Settle();
            return;
        }
        var watch = Stopwatch.StartNew();
        for (;;)
        {
            Drain();
            if (until() || watch.ElapsedMilliseconds >= milliseconds) return;
            Thread.Sleep(1);
        }
    }

    void Settle()
    {
        var watch = Stopwatch.StartNew();
        var queuedWorkRan = Task.Run(() => { });
        for (int turn = 1, quiet = 0;; turn++)
        {
            if (Drain()) quiet = 0;
            if (queuedWorkRan.IsCompleted && PoolIdle())
            {
                quiet++;
                queuedWorkRan = Task.Run(() => { });
            }
            if (quiet > 3 && turn > 15 && watch.ElapsedMilliseconds >= 30) return;
            if (watch.Elapsed.TotalSeconds > 60) throw new TimeoutException("Session work never settled");
            Thread.Sleep(1);
        }
    }

    bool Drain()
    {
        bool worked = false;
        while (work.TryDequeue(out var action))
        {
            action();
            AfterWork?.Invoke();
            worked = true;
        }
        return worked;
    }

    static bool PoolIdle()
    {
        ThreadPool.GetMaxThreads(out int most, out _);
        ThreadPool.GetAvailableThreads(out int available, out _);
        return available == most && ThreadPool.PendingWorkItemCount == 0;
    }
}

sealed class FakeTime : TimeProvider
{
    long now = 1_000_000_000;
    internal TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
    public override TimeZoneInfo LocalTimeZone => Zone;
    readonly List<FakeTimer> timers = [];
    public override long TimestampFrequency => 1_000_000_000;
    public override long GetTimestamp() => now;
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero).AddTicks(now / 100);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (timers) timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    internal long Now => now;
    internal int Pending
    {
        get { lock (timers) return timers.Count(timer => timer.Due != null); }
    }

    internal void Advance(TimeSpan span, Loop loop)
    {
        long target = now + span.Ticks * 100;
        for (;;)
        {
            FakeTimer? next;
            lock (timers) next = timers.Where(timer => timer.Due is { } due && due <= target).MinBy(timer => timer.Due);
            if (next == null) break;
            now = Math.Max(now, next.Due!.Value);
            next.Fire();
            loop.Pump();
        }
        now = target;
        loop.Pump();
    }

    sealed class FakeTimer(FakeTime time, TimerCallback callback, object? state) : ITimer
    {
        internal long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : time.now + dueTime.Ticks * 100;
            return true;
        }

        internal void Fire()
        {
            Due = null;
            callback(state);
        }

        public void Dispose() => Due = null;
        public ValueTask DisposeAsync()
        {
            Due = null;
            return default;
        }
    }
}

sealed class FakePeer(int index) : IRealtimePeer
{
    internal readonly int Index = index;
    internal readonly List<string> Sent = [];
    internal readonly List<bool> Microphones = [];
    internal readonly TaskCompletionSource Started = new();
    internal bool Disposed;
    internal int Starts;
    internal bool Broken;
    internal Action? Sending;
    public event Action<string>? Message;
    public event Action<Exception>? Failed;
    public event Action<bool>? IceChanged;
    public event Action<bool>? SlowConnectionChanged;
    public event Action? KeyFrameRequested { add { } remove { } }
    public event Action<byte[]>? Opus { add { } remove { } }
    public bool Expired { get; internal set; }
    public bool MicrophoneEnabled { get; private set; }
    public double MicrophoneLevel => 0;
    public Task StartAsync(Func<string, Task<string>> signal, CancellationToken token)
    {
        Starts++;
        return Started.Task.WaitAsync(token);
    }

    public void Send(string json)
    {
        if (Disposed || Broken) throw new InvalidOperationException("Peer closed");
        Sent.Add(json);
        Sending?.Invoke();
    }

    internal readonly List<System.Text.Json.Nodes.JsonNode> Records = [];
    internal readonly List<double> Tails = [];
    internal int Pushes;
    internal long Maximum;
    public void SeekBitrate(long maximum) => Maximum = maximum;
    public event Action<string?>? RecordingFailed;
    public void Record(byte[] command) => Records.Add(System.Text.Json.Nodes.JsonNode.Parse(command)!);
    public void FinishRecording(double seconds) => Tails.Add(seconds);
    internal void FailRecording(string? reason = null) => RecordingFailed?.Invoke(reason);

    public bool TryPush(byte[] annexB, long captureTicks)
    {
        Interlocked.Increment(ref Pushes);
        return true;
    }

    public void SetMicrophoneEnabled(bool enabled)
    {
        MicrophoneEnabled = enabled;
        Microphones.Add(enabled);
    }

    internal void Receive(string json) => Message?.Invoke(json);
    internal void Fail(string reason) => Fail(new IOException(reason));
    internal void Fail(Exception error) => Failed?.Invoke(error);
    internal void Ice(bool connected) => IceChanged?.Invoke(connected);
    internal void Slow(bool slow) => SlowConnectionChanged?.Invoke(slow);
    internal IEnumerable<JsonElement> Messages(string type) =>
        Sent.Select(text => JsonDocument.Parse(text).RootElement).Where(item => item.GetProperty("type").GetString() == type);

    public void Dispose() => Disposed = true;
    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return default;
    }
}

sealed class FakeHost(Loop loop) : ISessionHost
{
    sealed class QuietTimer : ISessionTimer
    {
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    internal readonly List<(string Text, bool Error)> Statuses = [];
    internal readonly List<string> Restored = [];
    internal string Prompt = "";
    internal int Endings;
    internal bool Exited;
    internal string Status => Statuses.Count == 0 ? "" : Statuses[^1].Text;

    internal readonly Dictionary<int, Action> Ticks = [];
    public ISessionTimer CreateTimer(int interval, Action tick)
    {
        Ticks[interval] = tick;
        return new QuietTimer();
    }
    public ILatencyDisplay OpenLatencyDisplay() => throw new InvalidOperationException("Unexpected latency display");
    public void Post(Action action) => loop.Enqueue(action);
    public bool HasFocus => false;
    public bool ComposerVisible { get; set; }
    public bool OwnsPointer(Point position) => false;
    public bool InputMonitored => true;
    public bool ApplySharingPolicy() => true;
    public int SelectedDisplay => 0;
    public void DisplaySelected(int index) { }
    public void SetStatus(string text, bool isError, bool copy, bool diagnostics, bool keepsFailed)
    {
        Statuses.Add((text, isError));
        if (!keepsFailed) Prompt = Bar.Release(Prompt);
    }
    public void RefreshComposer() { }
    internal Func<string?>? Sharing;
    public void RefreshSharing()
    {
        if (Sharing?.Invoke() is { } text) Statuses.Add((text, false));
    }
    public void MicrophoneGateChanged() => RefreshSharing();
    internal readonly List<ComposerBar.Event> Left = [];
    public void Leave(ComposerBar.Event change) => Left.Add(change);
    public void Expand(bool focus) { }
    internal readonly ComposerBar Bar = new();
    internal readonly List<ComposerBar.Failure> Failures = [];
    internal ComposerBar.ShownNotice? Card => Bar.Update(ComposerBar.Event.Synchronize, new(), 0).Shown.Rows
        .OfType<ComposerBar.Row.Notice>().Select(row => row.Shown).FirstOrDefault(notice => notice.Source == ComposerBar.Source.Work);

    public void RestorePrompt(string text)
    {
        Restored.Add(text);
        Prompt = Bar.Restore(text, Prompt);
    }

    public void Fail(ComposerBar.Failure failure)
    {
        Failures.Add(failure);
        if (failure.Text != null) Restored.Add(failure.Text);
        Prompt = Bar.Fail(failure, Prompt);
    }

    public void ReturnPrompt(string text)
    {
        if (Prompt.Length == 0) Prompt = text;
    }

    internal readonly Dictionary<ComposerBar.Source, ComposerBar.Notice> Notices = [];
    public void ShowNotice(ComposerBar.Notice? notice, ComposerBar.Source source)
    {
        if (notice == null) Notices.Remove(source);
        else Notices[source] = notice;
    }

    public void Ended(bool exit)
    {
        Endings++;
        Exited = exit;
    }
    public void ProtectControls(string? type, Point point, bool dragging) { }
    public void RestoreControls() { }
    public void Preview(IReadOnlyList<CommandCore.Mark>? marks) { }
    public Task<bool> ConfirmAsync(Point local, string? action, double duration, Func<bool> active,
        Func<bool> canApprove, Action approve, CancellationToken token) => Task.FromResult(false);
}
