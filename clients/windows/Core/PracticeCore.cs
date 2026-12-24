using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

public static partial class UICore
{
    static readonly JsonSerializerOptions PracticeCodec = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public sealed record Practice(string Exercise, string Phrase, bool Suggested, string Hint, bool Achieved, string AchievedLabel,
        int? AdvanceMs, Practice.IPage Page)
    {
        public interface IPage;
        public sealed record Button(string Title, bool Enabled);

        public sealed record Field(string Id, string Label, string Placeholder, string Text, string? Error, double? Anchor);
        public sealed record Line(string Quantity, string Name, string Amount);
        public sealed record Total(string Id, string Label, string Amount);
        public sealed record Receipt(string Label, string Merchant, string Place, string Date, Line[] Lines, Total[] Totals);
        public sealed record Expense(string Heading, string Required, string DateHeading, string ItemsHeading, string PaymentHeading,
            Field[] Fields, string? Invalid, int Filled, int Count, string Progress, bool Submitted, Button Submit, Receipt Receipt) : IPage;

        public sealed record Event(int Owner, string Name, double Start, double End, string Label);
        public sealed record Hour(double At, string Label);
        public sealed record Calendar(string Title, string Date, bool Second, bool CanMove, string[] Owners, double Minutes, double Length,
            Hour[] Hours, Event[] Events, double? Start, bool Conflict, string Status, bool Saved, Button Schedule) : IPage;

        public sealed record Mark(double At, string Label);
        public sealed record Podcast(string Title, double Total, double Start, double End, string StartValue, string EndValue, Mark[] Marks,
            string Waveform, string? Warning, bool Saved, Button Save) : IPage;

        public sealed record Row(int Id, string Number, string Date, string Merchant, string Reference, string Amount, bool Selected, string Value);
        public sealed record Ledger(string Title, string[] Columns, Row[] Rows, bool Missing, string Status, string Total, Button Remove) : IPage;

        internal static Practice? Decode(JsonNode? value)
        {
            if (value == null) return null;
            string exercise = value["exercise"]!.GetValue<string>();
            var page = value["page"]!;
            return new(exercise, value["phrase"]!.GetValue<string>(), value["suggested"]!.GetValue<bool>(), value["hint"]!.GetValue<string>(),
                value["achieved"]!.GetValue<bool>(), value["achievedLabel"]!.GetValue<string>(), value["advanceMs"]?.GetValue<int>(),
                exercise switch
                {
                    "expenseForm" => page.Deserialize<Expense>(PracticeCodec)!,
                    "scheduleMeeting" => page.Deserialize<Calendar>(PracticeCodec)!,
                    "podcastTrim" => page.Deserialize<Podcast>(PracticeCodec)!,
                    "removeDuplicates" => page.Deserialize<Ledger>(PracticeCodec)!,
                    _ => throw new InvalidDataException($"Unknown exercise {exercise}")
                });
        }

        public static JsonNode? Configured(string[] arguments)
        {
            int flag = Array.IndexOf(arguments, "--onboarding-practice");
            if (flag < 0 || flag + 1 >= arguments.Length) return null;
            try { return JsonNode.Parse(arguments[flag + 1]); }
            catch (JsonException) { return null; }
        }
    }

    public abstract record PracticeAction
    {
        public sealed record Edit(string Field, string Text) : PracticeAction;
        public sealed record Leave(string Field) : PracticeAction;
        public sealed record Submit : PracticeAction;
        public sealed record Day(bool Second) : PracticeAction;
        public sealed record Select(double Y) : PracticeAction;
        public sealed record Move(bool Later) : PracticeAction;
        public sealed record Schedule : PracticeAction;
        public sealed record Drag(string Edge, double X, double Width) : PracticeAction;
        public sealed record Nudge(string Edge, bool Later) : PracticeAction;
        public sealed record Save : PracticeAction;
        public sealed record Toggle(int Row) : PracticeAction;
        public sealed record Remove : PracticeAction;

        internal JsonObject Request => this switch
        {
            Edit(var field, var text) => new() { ["action"] = "edit", ["field"] = field, ["text"] = text },
            Leave(var field) => new() { ["action"] = "leave", ["field"] = field },
            Submit => new() { ["action"] = "submit" },
            Day(var second) => new() { ["action"] = "day", ["second"] = second },
            Select(var y) => new() { ["action"] = "select", ["y"] = y },
            Move(var later) => new() { ["action"] = "nudge", ["later"] = later },
            Schedule => new() { ["action"] = "schedule" },
            Drag(var edge, var x, var width) => new() { ["action"] = "drag", ["edge"] = edge, ["x"] = x, ["width"] = width },
            Nudge(var edge, var later) => new() { ["action"] = "nudge", ["edge"] = edge, ["later"] = later },
            Save => new() { ["action"] = "save" },
            Toggle(var row) => new() { ["action"] = "toggle", ["row"] = row },
            Remove => new() { ["action"] = "remove" },
            _ => throw new InvalidOperationException($"Unknown practice action {this}")
        };
    }

    public sealed record Scrollbar(bool Visible, double At, double Thumb, double Offset, double Percent, double? Grab)
    {
        public abstract record Move
        {
            public sealed record Press(double Y) : Move;
            public sealed record Drag(double Y, double Grab) : Move;
            public sealed record Wheel(double Delta, bool Precise) : Move;
            public sealed record Show(double Top, double Bottom, double? Anchor) : Move;

            internal JsonObject Request => this switch
            {
                Press(var y) => new() { ["move"] = "press", ["y"] = y },
                Drag(var y, var grab) => new() { ["move"] = "drag", ["y"] = y, ["grab"] = grab },
                Wheel(var delta, var precise) => new() { ["move"] = "wheel", ["delta"] = delta, ["precise"] = precise },
                Show(var top, var bottom, var anchor) => new() { ["move"] = "show", ["top"] = top, ["bottom"] = bottom, ["anchor"] = anchor },
                _ => throw new InvalidOperationException($"Unknown scroll move {this}")
            };
        }
    }

    public static Scrollbar Scroll(double container, double content, double inset, double at, Scrollbar.Move? move = null)
    {
        var request = move?.Request ?? new JsonObject();
        request["op"] = "scroll";
        request["container"] = container;
        request["content"] = content;
        request["inset"] = inset;
        request["at"] = at;
        return Call(request)["ok"]?.Deserialize<Scrollbar>(PracticeCodec) ?? throw new InvalidDataException("UI core: scroll");
    }

    static readonly Lazy<(byte[] Wav, double[] Bars)> recording = new(() =>
    {
        var reply = Call(new JsonObject { ["op"] = "recording" })["ok"]!;
        return (Convert.FromBase64String(reply["wav"]!.GetValue<string>()),
            reply["bars"]!.AsArray().Select(bar => bar!.GetValue<double>()).ToArray());
    });

    public static (byte[] Wav, double[] Bars) Recording => recording.Value;
}
