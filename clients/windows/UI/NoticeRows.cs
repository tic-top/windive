sealed partial class Realtime
{
    sealed class NoticeRow : IDisposable
    {
        internal readonly NoticeLabel Title = new() { AutoSize = false, UseMnemonic = false, Wraps = true, BackColor = Mist, ForeColor = Ink };
        internal readonly NoticeIcon Icon = new() { Visible = false, BackColor = Mist, ForeColor = Ink };
        internal readonly NoticeButton Action = new("") { Visible = false };
        internal readonly NoticeButton Dismiss = new(UICore.Text("composer.dismissNotice"), cross: true) { Visible = false };
        internal ComposerBar.Row? Shown;

        internal NoticeRow(Realtime window)
        {
            Action.Click += (_, _) =>
            {
                if (Shown is ComposerBar.Row.Notice { Shown: { Action: { } action } notice }) window.PerformNotice(action, notice);
            };
            Dismiss.Click += (_, _) =>
            {
                if (Shown is ComposerBar.Row.Notice notice) window.viewState.Bar.Dismiss(notice.Shown.Source);
            };
        }

        internal Control[] Controls => [Icon, Title, Action, Dismiss];

        internal void Show(ComposerBar.Row? row)
        {
            Shown = row;
            var notice = (row as ComposerBar.Row.Notice)?.Shown;
            Icon.Show(notice?.Icon);
            Title.Visible = row != null;
            Title.Replace(row?.Title ?? "", fades: row is not (null or ComposerBar.Row.Notice));
            Title.AccessibleDescription = notice?.Detail;
            Action.Visible = notice?.ActionTitle != null;
            Action.Text = Action.AccessibleName = notice?.ActionTitle ?? "";
            Dismiss.Visible = notice?.Dismissible == true;
        }

        public void Dispose()
        {
            foreach (var control in Controls) control.Dispose();
        }
    }

    readonly record struct RowLayout(NoticeRow Row, int Width, int Height, int Title);

    NoticeRow[] noticeRows = [];

    void ConnectBar()
    {
        noticeRows = [new(this), new(this), new(this)];
        viewState.Bar.ComposingChanged += controller.SetComposing;
        viewState.Bar.Changed += BarChanged;
        viewState.Bar.Closed += source =>
        {
            if (source == ComposerBar.Source.Work) DismissNotice();
        };
        ConnectNotices();
        Disposed += (_, _) => viewState.Bar.Dispose();
    }

    void BarChanged()
    {
        if (Disposing || IsDisposed) return;
        bool orb = viewState.Bar.Presentation.Form == ComposerBar.Form.Orb;
        if (orb && !compact && Visible) CollapseComposer();
        else if (!orb && compact) ShowWindow(false);
        else UpdateComposer();
    }

    void LeaveComposer(ComposerBar.Event change)
    {
        if (controller.Pattern || controller.Stopping) return;
        SetComposerFocus(false, false, WindowState);
        UpdateBar();
        viewState.Bar.Send(change);
        if (compact || !Visible) return;
        LeaveInput();
        UpdateComposer();
    }

    void UpdateBar() => viewState.UpdateBar(prompt.Text, promptMeasure.Of(prompt.Text, editorFont, DeviceDpi, InputLimits));

    void ShowRows()
    {
        var shown = viewState.Bar.Presentation;
        var rows = (compact ? new[] { shown.Below, shown.Bottom } : [shown.Top, shown.Below, shown.Bottom])
            .OfType<ComposerBar.Row>()
            .Where(Decoration.ShowsText)
            .Where(row => row is not ComposerBar.Row.Notice { Shown: { Source: ComposerBar.Source.Work, Action: null } } || !hasNotice || showsIssue)
            .ToArray();
        for (int index = 0; index < noticeRows.Length; index++)
        {
            var row = noticeRows[index];
            row.Show(index < rows.Length ? rows[index] : null);
            noticeBubble?.Tips.SetToolTip(row.Title, row.Title.AccessibleDescription);
        }
    }

    RowLayout[] MeasureRows(int limit)
    {
        int Px(float n) => Realtime.Px(this, n);
        var unbounded = new Size(int.MaxValue, int.MaxValue);
        return noticeRows.Where(row => row.Shown != null).Select(row =>
        {
            row.Title.Font = status.Font;
            int actions = (row.Icon.Visible ? Px(NoticeIcon.Room) : 0) + (row.Action.Visible ? row.Action.Fit(Px(16)) + Px(10) : 0) + (row.Dismiss.Visible ? Px(30) : 0);
            int title = Math.Min(TextRenderer.MeasureText(row.Title.Text, status.Font, unbounded, TextFormatFlags.NoPrefix).Width + Px(2),
                Math.Max(Px(40), limit - actions));
            int line = TextRenderer.MeasureText("Ag", status.Font, unbounded, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Height;
            int lines = row.Shown is ComposerBar.Row.Notice notice ? notice.Shown.Lines : 1;
            int text = Math.Min(lines * line,
                TextRenderer.MeasureText(row.Title.Text, status.Font, new Size(title, int.MaxValue), NoticeLabel.Flags).Height);
            return new RowLayout(row, title + actions, Math.Max(text, actions > 0 ? Px(22) : 0), title);
        }).ToArray();
    }

    void PlaceRow(RowLayout layout, int left, int top)
    {
        int Px(float n) => Realtime.Px(this, n);
        var (row, _, height, title) = layout;
        if (row.Icon.Visible)
        {
            row.Icon.SetBounds(left, top + (height - Px(NoticeIcon.Side)) / 2, Px(NoticeIcon.Side), Px(NoticeIcon.Side));
            left += Px(NoticeIcon.Room);
        }
        row.Title.SetBounds(left, top, title, height);
        int x = left + title;
        if (row.Action.Visible)
        {
            row.Action.SetBounds(x + Px(10), top + (height - Px(22)) / 2, row.Action.Fit(Px(16)), Px(22));
            x = row.Action.Right;
        }
        if (row.Dismiss.Visible) row.Dismiss.SetBounds(x + Px(10), top + (height - Px(20)) / 2, Px(20), Px(20));
    }

    void PerformNotice(ComposerBar.Action action, ComposerBar.ShownNotice notice)
    {
        switch (action)
        {
            case ComposerBar.Action.Retry or ComposerBar.Action.SwitchModelAndRetry: Retry(); break;
            case ComposerBar.Action.SignIn: ShowSetup(); break;
            case ComposerBar.Action.AccessibilitySettings or ComposerBar.Action.ScreenSettings
                or ComposerBar.Action.CheckScreenRecording: UpdateSharingStatus(); break;
            case ComposerBar.Action.AllowMicrophone: Speak(); break;
            case ComposerBar.Action.MicrophoneSettings: SkydiveSetup.OpenMicrophoneSettings(); break;
            case ComposerBar.Action.EngineSettings: ShowSettings(); break;
            case ComposerBar.Action.Edit: EditFailed(); break;
            case ComposerBar.Action.Source:
                if (notice.Link is { } link) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })?.Dispose();
                viewState.Bar.Perform(notice);
                break;
            default: throw new InvalidDataException($"Unknown notice action {action}");
        }
    }
}
