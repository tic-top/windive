using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

static class OutboxScenarios
{
    static OutboxScenarios()
    {
        if (!OperatingSystem.IsWindows())
            System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) => name == "winsqlite3.dll"
                ? System.Runtime.InteropServices.NativeLibrary.Load("/usr/lib/libsqlite3.dylib") : 0;
    }

    static void Check(bool valid, string what = "", [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Outbox assertion failed at line {line} {what}");
    }

    internal static void With(Action<TaskLedger.Location> work, bool? outbox = true)
    {
        var location = new TaskLedger.Location(Path.Combine(Path.GetTempPath(), "openskydive-tasks-" + Guid.NewGuid().ToString("N")),
            _ => Enumerable.Repeat((byte)43, 32).ToArray(), outbox);
        try { work(location); }
        finally { if (Directory.Exists(location.Directory)) Directory.Delete(location.Directory, true); }
    }

    static JsonArray Pending(Rig rig) => rig.Controller.Ledger!.Respond("pending")["ok"]!.AsArray();

    internal static JsonNode? Connect(Rig rig, string id, int? echo = null)
    {
        var session = rig.Controller.OfferRequest("v=0")["session"]!;
        var peer = rig.Peers[^1];
        rig.Controller.Bind(id);
        peer.Started.TrySetResult();
        rig.Pump();
        peer.Receive(new JsonObject
        {
            ["type"] = "session.created",
            ["session"] = new JsonObject
            {
                ["id"] = id, ["state_revision"] = echo ?? session["state_snapshot"]!["revision"]!.GetValue<int>(),
                ["window_index"] = 0, ["history"] = session["history"]!.DeepClone()
            }
        }.ToJsonString());
        rig.Pump();
        return session["input"]?.AsArray().FirstOrDefault();
    }

    static string[] Texts(FakePeer peer) =>
        peer.Messages("input.text.append").Select(text => text.GetProperty("text").GetString()!).ToArray();

    internal static void Accept(Rig rig, string id)
    {
        rig.Peers[^1].Receive(JsonSerializer.Serialize(new
            { type = "input.accepted", delivery = "inference_transport", client_event_id = id, submission_id = id }));
        rig.Pump();
    }

    static void SettleTask(Rig rig, int revision, string id)
    {
        var update = TaskUpdate(revision, revision + 1);
        update["update"]!["upsert_tasks"]![0]!["submission_id"] = id;
        rig.Peers[^1].Receive(update.ToJsonString());
        rig.Pump();
    }

    static JsonObject TaskUpdate(int revision, int task) => new()
    {
        ["type"] = "memory.update", ["event_id"] = "e", ["update"] = new JsonObject
        {
            ["update_id"] = "u" + task, ["base_revision"] = revision, ["next_task_id"] = task + 1,
            ["upsert_tasks"] = new JsonArray(new JsonObject
            {
                ["id"] = task, ["title"] = "Task", ["request"] = "r", ["source"] = "typed", ["state"] = "active",
                ["hidden"] = false, ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            }),
            ["delete_task_ids"] = new JsonArray(), ["upsert_files"] = new JsonArray(), ["delete_file_ids"] = new JsonArray(),
            ["upsert_items"] = new JsonArray(), ["delete_item_ids"] = new JsonArray()
        }
    };

    static void Drop(Rig rig, int delay)
    {
        rig.Peers[^1].Fail("channel closed");
        rig.Pump();
        rig.Advance(delay);
    }

    internal static void CarriedText() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        Check(Pending(rig).Count == 1, "stored before connecting");
        var input = Connect(rig, "s1")!;
        string id = input["submission_id"]!.GetValue<string>();
        Check(input["content"]![0]!["text"]!.GetValue<string>() == Rig.Task, input.ToJsonString());
        rig.Frame();
        Check(Texts(rig.Peers[0]).Length == 0 && rig.State.Task == "submitting" && rig.Host.Prompt == "", rig.State.Task);
        Accept(rig, id);
        Check(rig.State.Task == "working" && Pending(rig)[0]!["accepted"]!.GetValue<bool>(), rig.State.Task);
        Drop(rig, 1000);
        Check(Connect(rig, "s2")?["submission_id"]?.GetValue<string>() == id, "the same submission goes out again");
        rig.Frame();
        Check(Texts(rig.Peers[1]).Length == 0);
        SettleTask(rig, 0, id);
        Check(Pending(rig).Count == 0, "a task update settles it");
        Drop(rig, 2000);
        Check(Connect(rig, "s3") == null, "a settled text stays home");
        rig.Frame();
        Check(Texts(rig.Peers[2]).Length == 0 && rig.Host.Restored.Count == 0);
    });

    internal static void LongText() => With(location =>
    {
        string text = new('字', 683);
        using var rig = new Rig(tasks: location, task: text);
        Check(Connect(rig, "s1") == null);
        rig.Frame();
        Check(Texts(rig.Peers[0]).SequenceEqual([text]), Texts(rig.Peers[0]).Length.ToString());
        var sent = rig.Peers[0].Messages("input.text.append").Single();
        Check(sent.GetProperty("event_id").GetString() == sent.GetProperty("submission_id").GetString());
    });

    internal static void LaterTextWaits() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).Length == 0 && Pending(rig).Count == 2, "stored, not sent");
        Accept(rig, id);
        Check(Texts(rig.Peers[0]).Length == 0, "a receipt alone does not settle the first");
        SettleTask(rig, 0, id);
        Check(Texts(rig.Peers[0]).SequenceEqual(["two"]));
        rig.Accept(rig.Peers[0], rig.Peers[0].Messages("input.text.append").Single());
        Check(rig.State.Task == "working", rig.State.Task);
    });

    internal static void StoppedText() => With(location =>
    {
        using (var rig = new Rig(tasks: location))
        {
            Connect(rig, "s1");
            rig.Frame();
            rig.Peers[0].Fail("channel closed");
            rig.Pump();
            Check(rig.Controller.Waiting);
            rig.Controller.CancelReconnect();
            rig.Pump();
            Check(!rig.Controller.Running);
        }
        using var ledger = new TaskLedger(location, "acct-1", "https://chatgpt.com/realtime/sd");
        Check(ledger.Respond("pending")["ok"]!.AsArray().Count == 0, "the next session cannot run it");
    });

    internal static void DeclinedStore() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        Check(Connect(rig, "s1", echo: 41) != null);
        rig.Frame();
        Check(Texts(rig.Peers[0]).Length == 0, "the first request already carried it");
        Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).SequenceEqual(["two"]), "without a store it goes out at once");
    });

    static void Damage(TaskLedger.Location location, string sql)
    {
        using var db = new LedgerSQLite(Directory.GetFiles(location.Directory, "*.sqlite").Single());
        db.Execute(sql);
    }

    static TaskLedger Next(TaskLedger.Location location) => new(location, "acct-1", "https://chatgpt.com/realtime/sd");

    static void Refuse(Rig rig, string id, string type = "service_unavailable_error", string code = "model_busy")
    {
        rig.Peers[^1].Receive(JsonSerializer.Serialize(new
            { type = "error", error = new { type, code, message = "Refused", client_event_id = id } }));
        rig.Pump();
    }

    internal static void ClearedWhileConnecting() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        var session = rig.Controller.OfferRequest("v=0")["session"]!;
        Check(session["input"] != null, "carried");
        rig.Controller.ForgetTasks();
        rig.Controller.Bind("s1");
        rig.Peers[0].Started.TrySetResult();
        rig.Pump();
        rig.Peers[0].Receive(new JsonObject
        {
            ["type"] = "session.created",
            ["session"] = new JsonObject
                { ["id"] = "s1", ["state_revision"] = 0, ["window_index"] = 0, ["history"] = session["history"]!.DeepClone() }
        }.ToJsonString());
        rig.Pump();
        rig.Frame();
        Check(Texts(rig.Peers[0]).Length == 0, "the first request already carried it");
        Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).SequenceEqual(["two"]), "later text goes out at once");
    });

    internal static void ClearedBeforeARetry() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        Check(rig.Controller.HistoryFields["input"] != null, "carried");
        rig.Controller.Bind("s1");
        rig.Peers[0].Started.TrySetResult();
        rig.Pump();
        rig.Peers[0].Receive("""{"type":"error","error":{"code":"history_already_started","message":"Started"}}""");
        rig.Pump();
        Check(rig.Peers.Count == 2, "the refused format is replaced");
        rig.Controller.ForgetTasks();
        JsonNode? posted = null;
        rig.Controller.Exchange(resume =>
        {
            posted = rig.Controller.OfferRequest("v=0", resume)["session"];
            return Task.FromResult(("s2", ""));
        }).GetAwaiter().GetResult();
        Check(posted!["input"]?[0]?["content"]?[0]?["text"]?.GetValue<string>() == Rig.Task, posted.ToJsonString());
        Check(posted["history"] == null && posted["state_snapshot"] == null, posted.ToJsonString());
    });

    internal static void ClearedWithTextWaiting() => With(location =>
    {
        using (var rig = new Rig(tasks: location))
        {
            Connect(rig, "s1");
            rig.Frame();
            Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).Length == 0);
            rig.Controller.ForgetTasks();
            Check(Texts(rig.Peers[0]).SequenceEqual(["two"]) && rig.Host.Restored.Count == 0, "a live session sends it");
        }
        using (var rig = new Rig(tasks: location))
        {
            Connect(rig, "s2");
            rig.Frame();
            Check(rig.Controller.Submit("two"));
            rig.Peers[0].Fail("channel closed");
            rig.Pump();
            rig.Controller.ForgetTasks();
            Check(rig.Host.Restored.SequenceEqual(["two"]), "a lost session puts it back");
        }
    });

    internal static void CrashedText() => With(location =>
    {
        using (var crashed = Next(location))
        {
            crashed.Start();
            crashed.Submit("old", "old");
        }
        using var rig = new Rig(tasks: location);
        Check(Connect(rig, "s1")?["content"]?[0]?["text"]?.GetValue<string>() == Rig.Task, "the old text does not start by itself");
        Check(Pending(rig).Single()!["text"]!.GetValue<string>() == Rig.Task);
    });

    internal static void RefusedText() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).Length == 0, "the later text waits");
        Refuse(rig, id);
        Check(rig.Controller.Live && Texts(rig.Peers[0]).SequenceEqual(["two"]), "a refused text makes way");
        Check(Pending(rig).Single()!["text"]!.GetValue<string>() == "two");
    });

    internal static void TooLongText()
    {
        foreach (bool stored in new[] { true, false })
            foreach (string draft in new[] { "", "draft" })
                With(location =>
                {
                    using var rig = new Rig(tasks: location);
                    string? id = Connect(rig, "s1")?["submission_id"]?.GetValue<string>();
                    rig.Frame();
                    id ??= rig.Peers[0].Messages("input.text.append").Single().GetProperty("event_id").GetString();
                    rig.Host.Prompt = draft;
                    Refuse(rig, id!, "invalid_request_error", "input_too_large");
                    Check(rig.Controller.Live && !rig.Controller.State.Working, "the session goes on");
                    Check(rig.Host.Prompt == (draft.Length == 0 ? Rig.Task : draft), "the text returns to an empty field only");
                    Check(rig.Host.Statuses.Contains(("This request is too long for the model. Shorten it and submit again.", true)), "it says why");
                    Check(rig.Controller.Submit("short") && Texts(rig.Peers[0]).Last() == "short", "a shorter text goes out");
                }, outbox: stored ? true : null);
    }

    internal static void RefusedBeforeTheFirstFrame()
    {
        foreach (bool shown in new[] { true, false })
            With(location =>
            {
                using var rig = new Rig(tasks: location);
                Refuse(rig, Connect(rig, "s1")!["submission_id"]!.GetValue<string>(), "invalid_request_error", "input_too_large");
                Check(rig.Controller.Live && rig.Host.Prompt == Rig.Task, "the text comes back: " + rig.Host.Prompt);
                if (shown) rig.Frame();
                Check(Texts(rig.Peers[0]).Length == 0 && rig.Host.Prompt == Rig.Task, "the first frame leaves it there: " + rig.Host.Prompt);
                Drop(rig, 1000);
                Check(Connect(rig, "s2") == null, "a new connection does not carry it");
                rig.Frame();
                Check(Texts(rig.Peers[1]).Length == 0 && rig.Host.Prompt == Rig.Task && rig.Host.Restored.Count == 0, "or send it");
            });
    }

    internal static void FailedText() => With(location =>
    {
        string id;
        using (var rig = new Rig(tasks: location))
        {
            id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
            rig.Frame();
            Refuse(rig, id, "invalid_request_error", "forbidden");
            rig.Pump(() => !rig.Controller.Running);
            Check(!rig.Controller.Running && rig.Host.Prompt == "", "a text kept in the store is not in the field too: " + rig.Host.Prompt);
        }
        using var next = new Rig(tasks: location, task: "two");
        var input = Connect(next, "s2")!;
        Check(input["submission_id"]!.GetValue<string>() == id && input["content"]![0]!["text"]!.GetValue<string>() == Rig.Task, input.ToJsonString());
        next.Frame();
        Check(Texts(next.Peers[0]).Length == 0, "the new text waits");
        Refuse(next, id, "invalid_request_error", "input_too_large");
        Check(next.Controller.Live && next.Host.Prompt == Rig.Task && Texts(next.Peers[0]).SequenceEqual(["two"]),
            "a kept text that is too long comes back: " + next.Host.Prompt);
    });

    internal static void LaterFailedText() => With(location =>
    {
        string id;
        using (var rig = new Rig(tasks: location))
        {
            string first = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
            rig.Frame();
            Accept(rig, first);
            SettleTask(rig, 0, first);
            Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).SequenceEqual(["two"]), "the later text goes out");
            id = rig.Peers[0].Messages("input.text.append").Single().GetProperty("event_id").GetString()!;
            Refuse(rig, id, "invalid_request_error", "forbidden");
            rig.Pump(() => !rig.Controller.Running);
            Check(!rig.Controller.Running && rig.Host.Prompt == "", "a later text kept in the store is not in the field too: " + rig.Host.Prompt);
        }
        using var next = new Rig(tasks: location, task: "three");
        var input = Connect(next, "s2")!;
        Check(input["submission_id"]!.GetValue<string>() == id && input["content"]![0]!["text"]!.GetValue<string>() == "two", input.ToJsonString());
    });

    internal static void QueuedTextComesBackFromASessionStore() => With(location =>
    {
        using var rig = new Rig(tasks: location, remember: false);
        string first = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).Length == 0, "the second text waits for the first");
        Refuse(rig, first, "invalid_request_error", "forbidden");
        rig.Pump(() => !rig.Controller.Running);
        Check(!rig.Controller.Running && rig.Host.Prompt.Contains("two"), "the waiting text comes back: " + rig.Host.Prompt);
    });

    internal static void LimitedText()
    {
        foreach (bool stored in new[] { true, false })
            foreach (string draft in new[] { "", "draft" })
                With(location =>
                {
                    using (var rig = new Rig(tasks: location))
                    {
                        Connect(rig, "s1");
                        rig.Frame();
                        rig.Host.Prompt = draft;
                        Refuse(rig, "", "rate_limit_error", "rate_limit_exceeded");
                        rig.Pump(() => !rig.Controller.Running);
                        Check(!rig.Controller.Running && rig.Host.Prompt == (draft.Length == 0 ? Rig.Task : draft), rig.Host.Prompt);
                        Check(rig.Host.Status == UICore.Text("notice.usageLimit"), rig.Host.Status);
                    }
                    using var ledger = Next(location);
                    Check(ledger.Respond("pending")["ok"]!.AsArray().Count == 0, "a usage limit withdraws the text");
                }, outbox: stored ? true : null);
    }

    internal static void UnexpectedRefusal() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        Connect(rig, "s1");
        rig.Frame();
        Refuse(rig, "other", "invalid_request_error", "input_too_large");
        Check(rig.Controller.Waiting && rig.Host.Prompt == "", "it reconnects");
    }, outbox: null);

    internal static void WithdrawnAfterAFailedWrite() => With(location =>
    {
        foreach (bool repaired in new[] { true, false })
        {
            using (var rig = new Rig(tasks: location))
            {
                string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
                rig.Frame();
                Damage(location, BlocksWrites);
                if (!repaired) Damage(location, BlocksDeletes);
                Accept(rig, id);
                rig.Controller.Ledger!.FinishWrites();
                if (repaired) Damage(location, "DROP TRIGGER stop");
                rig.Controller.Interrupt(StopCause.StopButton);
                rig.Pump(() => !rig.Controller.Running);
                Check(!rig.Controller.Running);
            }
            using var ledger = Next(location);
            Check(ledger.Respond("pending")["ok"]!.AsArray().Count == 0, $"the next session cannot run it, repaired {repaired}");
            Check(ledger.HasReset != repaired, "only a store that stays broken is rebuilt");
        }
    });

    const string BlocksWrites = "CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END";
    const string BlocksDeletes = "CREATE TRIGGER keep BEFORE DELETE ON rows BEGIN SELECT RAISE(ABORT, 'keep'); END";
    const string BlocksNewRows = "CREATE TRIGGER stop BEFORE INSERT ON rows WHEN EXISTS (SELECT 1 FROM rows) " +
        "AND NOT EXISTS (SELECT 1 FROM rows WHERE slot = NEW.slot) BEGIN SELECT RAISE(ABORT, 'stop'); END";

    internal static void UnsavedFirstText() => With(location =>
    {
        using (Next(location)) { }
        Damage(location, BlocksNewRows);
        using var rig = new Rig(tasks: location);
        Check(Connect(rig, "s1") == null, "an unsaved text is not carried");
        rig.Frame();
        Check(Texts(rig.Peers[0]).SequenceEqual([Rig.Task]), "it goes out directly");
        rig.Controller.ForgetTasks();
        Check(Texts(rig.Peers[0]).SequenceEqual([Rig.Task]), "clearing does not repeat it");
    });

    internal static void UnsavedLaterText() => With(location =>
    {
        foreach (bool lost in new[] { false, true })
        {
            using var rig = new Rig(tasks: location);
            Connect(rig, "s1");
            rig.Frame();
            Damage(location, BlocksWrites);
            Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).SequenceEqual(["two"]), "it goes out directly");
            Damage(location, "DROP TRIGGER stop");
            if (lost)
            {
                Drop(rig, 1000);
                Check(Connect(rig, "s2")?["content"]?[0]?["text"]?.GetValue<string>() == Rig.Task);
                rig.Frame();
                Check(Pending(rig).Count == 1 && Texts(rig.Peers[1]).Length == 0, "a reconnect does not store it again");
            }
            else
            {
                rig.Controller.ForgetTasks();
                Check(Texts(rig.Peers[0]).SequenceEqual(["two"]), "clearing does not repeat it");
            }
            rig.Controller.Interrupt(StopCause.StopButton);
            rig.Pump(() => !rig.Controller.Running);
        }
    });

    internal static void FailedWriteKeepsTheConnection() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        Check(rig.Controller.Submit("two") && Texts(rig.Peers[0]).Length == 0);
        Damage(location, BlocksWrites);
        Accept(rig, id);
        rig.Controller.Ledger!.FinishWrites();
        Accept(rig, id);
        Check(rig.Controller.Live && Texts(rig.Peers[0]).SequenceEqual(["two"]), "the waiting text goes out directly");
        Check(rig.Controller.Submit("three") && Texts(rig.Peers[0]).SequenceEqual(["two", "three"]));
        Damage(location, "DROP TRIGGER stop");
        Drop(rig, 1000);
        Check(Connect(rig, "s2")?["submission_id"]?.GetValue<string>() == id, "the unsettled text goes out again");
        rig.Frame();
        Check(Pending(rig).Count == 1 && Texts(rig.Peers[1]).Length == 0, "the others do not");
    });

    internal static void RefusedAfterItsReceipt() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        Check(rig.Controller.Submit("two"));
        Accept(rig, id);
        Refuse(rig, id, "invalid_request_error", "input_refused");
        Check(rig.Controller.Live && Texts(rig.Peers[0]).SequenceEqual(["two"]), "the next text goes out");
        Drop(rig, 1000);
        Check(Connect(rig, "s2")?["content"]?[0]?["text"]?.GetValue<string>() == "two", "the refused text stays home");
        Check(Pending(rig).Count == 1);
    });

    internal static void FailedWriteKeepsTheTasks() => With(location =>
    {
        using (var rig = new Rig(tasks: location))
        {
            string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
            rig.Frame();
            Accept(rig, id);
            SettleTask(rig, 0, id);
            rig.Controller.Ledger!.FinishWrites();
            Damage(location, BlocksWrites);
            Damage(location, BlocksDeletes);
            rig.Peers[0].Receive(TaskUpdate(1, 2).ToJsonString());
            rig.Pump();
            rig.Controller.Ledger!.FinishWrites();
            rig.Controller.Interrupt(StopCause.StopButton);
            rig.Pump(() => !rig.Controller.Running);
        }
        using var ledger = Next(location);
        Check(!ledger.HasReset && ledger.Tasks.Count == 1, "nothing is left to run, so the tasks stay");
    });

    internal static void LostStoreSendsTheText() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        Damage(location, "DROP TABLE rows");
        rig.Controller.Ledger!.Respond("accept", new() { ["id"] = id });
        rig.Controller.Ledger!.FinishWrites();
        rig.Peers[0].Fail("channel closed");
        rig.Pump();
        rig.Advance(1000);
        var session = rig.Controller.OfferRequest("v=0")["session"]!;
        Check(session["input"] == null && session["state_snapshot"] == null, "the store is left behind");
        rig.Connect(rig.Peers[1], "s2");
        rig.Frame();
        Check(Texts(rig.Peers[1]).SequenceEqual([Rig.Task]), "the first text goes out on the new connection");
    });

    internal static void RebuiltStoreKeepsTheText() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        string id = Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        Check(rig.Controller.Submit("two"));
        Damage(location, "UPDATE rows SET sealed = zeroblob(64)");
        rig.Controller.Ledger!.Respond("accept", new() { ["id"] = id });
        rig.Controller.Ledger!.FinishWrites();
        Drop(rig, 1000);
        Check(Connect(rig, "s2")?["content"]?[0]?["text"]?.GetValue<string>() == "two", "the waiting text moves to the new store");
    });

    internal static void Intents() => With(location =>
    {
        using var rig = new Rig(voice: true, tasks: location);
        Connect(rig, "s1");
        rig.Peers[0].Receive(TaskUpdate(0, 1).ToJsonString());
        rig.Pump();
        var replies = rig.Controller.Ledger!.Respond("intend", new()
            { ["id"] = "i1", ["action"] = "dismiss", ["taskIds"] = new JsonArray(1) })["replies"]!.AsArray();
        foreach (var reply in replies) rig.Controller.PeerSend(RealtimeHistory.EncodeReply(reply!, Guid.NewGuid()));
        var first = rig.Peers[0].Messages("task.dismiss").Single();
        Check(first.GetProperty("event_id").GetString() == "i1" && first.GetProperty("base_revision").GetInt32() == 1, first.ToString());
        Drop(rig, 1000);
        Connect(rig, "s2");
        Check(rig.Peers[1].Messages("task.dismiss").Single().GetProperty("event_id").GetString() == "i1", "the same ID goes out again");
    });

    internal static void OnByDefault() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        var carried = Connect(rig, "s1");
        Check(carried?["content"]![0]!["text"]!.GetValue<string>() == Rig.Task && Texts(rig.Peers[0]).Length == 0 && Pending(rig).Count == 1,
            "the text is stored and rides in the first request");
        rig.Frame();
        Check(Texts(rig.Peers[0]).Length == 0, "not sent a second time");
    }, outbox: null);

    internal static void CanBeTurnedOff() => With(location =>
    {
        using var rig = new Rig(tasks: location);
        Check(Pending(rig).Count == 0 && Connect(rig, "s1") == null && Texts(rig.Peers[0]).Length == 0, "waits for the first frame");
        rig.Frame();
        Check(Texts(rig.Peers[0]).SequenceEqual([Rig.Task]));
        rig.Accept(rig.Peers[0], rig.Peers[0].Messages("input.text.append").Single());
        Drop(rig, 1000);
        Check(Connect(rig, "s2") == null);
        rig.Frame();
        Check(Texts(rig.Peers[1]).Length == 0, "not resent");
    }, outbox: false);
}
