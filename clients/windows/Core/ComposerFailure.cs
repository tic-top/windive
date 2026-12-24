using System.IO;
using System.Text.Json.Nodes;

public sealed partial class ComposerBar
{
    public sealed record Failure
    {
        public abstract record Origin
        {
            public sealed record Server(string Code, string? Type) : Origin;
            public sealed record Local(string Category) : Origin;
            public sealed record Transport(bool Connected) : Origin;
        }

        public Origin? Cause { get; init; }
        public string? Message { get; init; }
        public string? Title { get; init; }
        public string? Text { get; init; }
        public bool Voice { get; init; }
    }

    public readonly record struct RetryPlan(string? Send, bool Voice);

    public string Fail(Failure failure, string draft)
    {
        var request = new JsonObject
        {
            ["message"] = failure.Message, ["title"] = failure.Title, ["text"] = failure.Text, ["voice"] = failure.Voice
        };
        switch (failure.Cause)
        {
            case null: break;
            case Failure.Origin.Server(var code, var type):
                request["serverCode"] = code;
                request["serverType"] = type;
                break;
            case Failure.Origin.Local(var category): request["category"] = category; break;
            case Failure.Origin.Transport(var connected):
                request["category"] = "transport";
                request["connected"] = connected;
                break;
            default: throw new InvalidDataException($"Unknown failure cause {failure.Cause}");
        }
        return DraftAfter("failed", draft, request);
    }

    public RetryPlan Retry(string draft)
    {
        var reply = Call(new JsonObject { ["op"] = "retry", ["draft"] = draft })!;
        return new(reply["send"]?.GetValue<string>(), reply["voice"]!.GetValue<bool>());
    }

    public string Sent(string text, string draft) => DraftAfter("sent", draft, new() { ["text"] = text });
    public string Edit(string draft) => DraftAfter("edit", draft, []);
    public string Restore(string text, string draft) => DraftAfter("restore", draft, new() { ["text"] = text });
    public string Release(string draft, string? returning = null) => DraftAfter("release", draft, new() { ["text"] = returning });

    public static bool Fits(string text) =>
        UICore.Call(new JsonObject { ["op"] = "fits", ["text"] = text })["ok"]!.GetValue<bool>();

    string DraftAfter(string op, string draft, JsonObject request)
    {
        request["op"] = op;
        request["draft"] = draft;
        string text = Call(request)!["draft"]!.GetValue<string>();
        return text == draft ? draft : text.ReplaceLineEndings();
    }
}
