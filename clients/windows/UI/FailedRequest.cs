sealed partial class Realtime
{
    bool showsIssue;

    void ISessionHost.Fail(ComposerBar.Failure failure)
    {
        showsIssue = hasNotice && failure.Cause != null;
        string draft = viewState.Bar.Fail(failure, prompt.Text);
        ReplaceDraft(draft);
        LayoutNoticeBubble();
    }

    void ISessionHost.RestorePrompt(string text) => ReplaceDraft(viewState.Bar.Restore(text, prompt.Text));

    void ReplaceDraft(string text)
    {
        if (prompt.Text == text) return;
        prompt.Text = text;
        prompt.SelectionStart = prompt.TextLength;
        UpdateComposer();
    }

    void ReleaseFailed(string? returning = null) => ReplaceDraft(viewState.Bar.Release(prompt.Text, returning));

    void EditFailed()
    {
        ReplaceDraft(viewState.Bar.Edit(prompt.Text));
        ShowWindow();
    }

    void Retry()
    {
        var plan = viewState.Bar.Retry(prompt.Text);
        if (plan.Send is { } text) Submit(text, reopen: false);
        else if (plan.Voice) Speak();
    }
}
