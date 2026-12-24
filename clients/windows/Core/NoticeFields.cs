using System.Text.Json.Nodes;

static class NoticeFields
{
    internal static ComposerBar.Notice? Parse(JsonNode? value) => value is not JsonObject fields ? null : new()
    {
        Issue = fields["issue"]?.GetValue<string>() switch
        {
            null => null,
            "safetyBlocked" => ComposerBar.Issue.SafetyBlocked,
            var name => throw new InvalidDataException($"Unknown notice issue {name}")
        },
        Message = fields["message"]!.GetValue<string>(), Detail = fields["detail"]?.GetValue<string>(),
        ActionTitle = fields["actionTitle"]?.GetValue<string>(),
        Link = fields["link"]?.GetValue<string>() is { } link ? new Uri(link) : null,
        Approval = fields["approval"]?.GetValue<string>(), Dismissible = fields["dismissible"]!.GetValue<bool>()
    };
}
