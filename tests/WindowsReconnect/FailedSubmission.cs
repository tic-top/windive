using System.Text.Json;

static class FailedSubmission
{
    static void Check(bool condition, string detail = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new InvalidOperationException($"FailedSubmission line {line}: {detail}");
    }

    static int Copies(FakeHost host) => host.Bar.Release(host.Prompt).Split(Rig.Task).Length - 1;

    static Rig Refused(string draft, string code)
    {
        var rig = new Rig();
        var peer = rig.Working();
        rig.Host.Prompt = draft;
        peer.Receive(JsonSerializer.Serialize(new { type = "error", error = new { code, message = "Denied" } }));
        rig.Pump();
        Check(!rig.Controller.Running, rig.State.Connection);
        return rig;
    }

    internal static void Run()
    {
        using (var empty = Refused("", "forbidden"))
        {
            Check(empty.Host is { Prompt: Rig.Task, Card: { Icon: "lock", Action: ComposerBar.Action.Retry } }, $"{empty.Host.Prompt} {empty.Host.Card}");
            Check(empty.Host.Bar.Retry(empty.Host.Prompt) == new ComposerBar.RetryPlan(Rig.Task, false));
            Check(empty.Host.Bar.Sent(Rig.Task, empty.Host.Prompt) == "");
        }
        using (var held = Refused("half a thought", "forbidden"))
        {
            Check(held.Host.Prompt == "half a thought", held.Host.Prompt);
            Check(held.Host.Bar.Retry(held.Host.Prompt).Send == Rig.Task);
            Check(held.Host.Bar.Sent(Rig.Task, held.Host.Prompt) == "half a thought");
            Check(Copies(held.Host) == 0);
        }
        foreach (var (name, copies, change) in new (string, int, Func<FakeHost, string>)[]
        {
            ("another notice", 1, host => host.Bar.Release(host.Prompt)), ("edit", 1, host => host.Bar.Edit(host.Prompt)),
            ("dismiss", 0, host => host.Bar.Dismiss(ComposerBar.Source.Work) ? host.Prompt : "not dismissed"),
            ("another request", 0, host => host.Bar.Sent(host.Prompt, host.Prompt))
        })
        {
            using var kept = Refused("half a thought", "forbidden");
            kept.Host.Prompt = change(kept.Host);
            Check(Copies(kept.Host) == copies && !kept.Host.Prompt.StartsWith("not"), $"{name}: {kept.Host.Prompt}");
        }
        using (var lost = new Rig())
        {
            lost.Peers[0].Started.TrySetException(new IOException("offline"));
            lost.Pump();
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                Check(lost.State.Connection == "waiting", lost.State.Connection);
                lost.Advance(1000 << attempt);
                lost.Peers[^1].Started.TrySetException(new IOException("offline"));
                lost.Pump();
            }
            Check(!lost.Controller.Running && lost.Host is { Prompt: Rig.Task, Card.Action: ComposerBar.Action.Retry }, $"{lost.Host.Card}");
            Check(Copies(lost.Host) == 1 && lost.Host.Failures.Count(failure => failure.Text != null) == 1, lost.Host.Prompt);
        }
        using (var live = new Rig())
        {
            var peer = live.Working();
            peer.Broken = true;
            live.Host.Prompt = "Second";
            Check(!live.Controller.Submit("Second") && live.Host is { Prompt: "Second", Card.Action: ComposerBar.Action.Retry }, live.Host.Prompt);
            live.Host.Prompt = "half a thought";
            foreach (int attempt in new[] { 1, 2 })
            {
                Check(!live.Controller.Submit("Second") && live.Host.Prompt == "half a thought", $"attempt {attempt}: {live.Host.Prompt}");
                Check(live.Host.Bar.Retry(live.Host.Prompt).Send == "Second", $"attempt {attempt}");
            }
            peer.Broken = false;
            Check(!live.Controller.Fits(new string('x', 8193)) && live.Host.Card is { Action: ComposerBar.Action.Edit });
            Check(!live.Controller.Submit(new string('y', 8193)) && live.Host.Card is { Action: ComposerBar.Action.Edit }, $"{live.Host.Card}");
        }
        using (var voice = new Rig(voice: true))
        {
            voice.Connect();
            voice.Frame();
            voice.Host.Prompt = "typed later";
            for (int attempt = 0; attempt < 4 && voice.Controller.Running; attempt++)
            {
                voice.Peers[^1].Fail("gone");
                voice.Pump();
                voice.Advance(1000 << attempt);
            }
            Check(!voice.Controller.Running && voice.Host.Card?.Action == ComposerBar.Action.Retry, $"{voice.Host.Card}");
            Check(voice.Host.Bar.Retry(voice.Host.Prompt) == new ComposerBar.RetryPlan(null, true) && voice.Host.Prompt == "typed later");
        }
        using (var editing = new Rig(voice: true))
        {
            editing.Connect();
            editing.Frame();
            var facts = new ComposerBar.Facts { VoiceOn = true };
            void Send(ComposerBar.Event change) =>
                editing.Controller.SetComposing(editing.Host.Bar.Update(change, facts, 0).Shown.Composing);
            Check(editing.Controller.Control.Submit == 1);
            editing.Controller.SetComposerFocus(true);
            editing.Host.Fail(new() { Cause = new ComposerBar.Failure.Origin.Local("taskNotStarted"), Message = "Not sent", Text = Rig.Task });
            Send(ComposerBar.Event.Synchronize);
            editing.Controller.SetComposerFocus(false);
            Check(editing.Controller.Control.Submit == 0, "the unsent text is still open");
            Send(ComposerBar.Event.LeaveInput);
            Check(editing.Controller.Control.Submit == 1 && editing.Host.Prompt == Rig.Task, "leaving the input lets the commands go on");
        }
        using (var stopped = new Rig())
        {
            stopped.Host.Prompt = "half a thought";
            stopped.Controller.StopPressed();
            stopped.Pump();
            Check(!stopped.Controller.Running && Copies(stopped.Host) == 1 && stopped.Host.Card == null, stopped.Host.Prompt);
        }
        Console.WriteLine("PASS a failed request keeps its text exactly once and its card offers Retry or Edit");
    }
}
