//! The one string catalog of both clients: every user-visible text of the
//! setup, the composer, its menu, the status menu, the settings and the
//! notices, keyed by id.
//!
//! Both hosts use the same English interface and Chinese client errors.
//! See `core/UI-DIVERGENCES.md` and `core/tests/fixtures/ui/copy.json`.

use serde_json::{Map, Value};

/// The client's own error notices outside `failure.*`: Chinese, as macOS raises
/// them (`OpenSkydiveError.message` in `Desktop.swift`, `ChatGPTSession.swift`,
/// `SkydiveRealtime.swift`).
/// Every other text is English.
pub const CLIENT_ERRORS: &[&str] = &[
    "notice.textTooLong",
    "notice.draftInvalid",
    "notice.resumeInvalid",
    "notice.targetChanged",
    "notice.screenChanged",
    "notice.captureFailed",
    "notice.loginHelperMissing",
    "notice.apiKey",
    "notice.signedOut",
    "notice.noLoginSession",
    "notice.noHttpResponse",
    "notice.signalFailed",
    "notice.invalidAnswer",
    "windows.timedOut",
    "windows.noFirstFrame",
    "windows.videoStalled",
    "windows.videoClosed",
    "windows.signal",
];

pub const COPY: &[(&str, &str)] = &[
    // Application and status menu (OpenSkydiveApp.swift).
    ("app.name", "OpenSkydive"),
    ("status.open", "Open Skydive"),
    ("status.stop", "Stop Skydive"),
    ("status.settings", "Settings…"),
    ("status.quit", "Quit OpenSkydive"),
    // Setup (Onboarding.swift).
    ("setup.title", "Set Up Skydive"),
    ("setup.close", "Close"),
    ("setup.back", "Back"),
    ("setup.mute", "Mute"),
    ("setup.unmute", "Unmute"),
    ("setup.wordmark", "Skydive"),
    ("setup.welcome.heading", "Welcome to Skydive"),
    ("setup.welcome.detail", "Control your computer at the speed of thought,\njust by speaking or typing."),
    ("setup.permissions.heading", "Skydive works with macOS"),
    ("setup.permissions.detail", "Allow both in System Settings to use your Mac with Skydive."),
    ("setup.permission.capture", "Screen Recording"),
    ("setup.permission.capture.detail", "Let Skydive see your screen while it is working."),
    ("setup.permission.control", "Device Control and Data Access"),
    ("setup.permission.control.detail", "Let Skydive click and type when you ask."),
    ("setup.permission.allowed", "Allowed"),
    ("setup.permission.allow", "Allow"),
    ("setup.permission.allowNamed", "Allow {title}"),
    ("setup.shortcut.heading", "Press Control–Space to open Skydive"),
    ("setup.shortcut.keys", "⌃ Space"),
    ("setup.account.heading", "Sign in with ChatGPT"),
    ("setup.account.checking", "Checking your ChatGPT account"),
    ("setup.account.detail", "Sign in with ChatGPT in the Codex or ChatGPT desktop app, then check again."),
    ("setup.microphone.heading", "Click {mic} to use Skydive with voice"),
    ("setup.microphone.denied", "Allow microphone access in System Settings to talk."),
    ("setup.ready.heading", "Skydive is ready"),
    ("setup.action.continue", "Continue"),
    ("setup.action.checkAgain", "Check again"),
    ("setup.action.openChatGPT", "Open desktop app"),
    ("setup.action.continueWithoutVoice", "Continue without voice"),
    ("setup.action.openSkydive", "Open Skydive"),
    // Composer (Composer.swift).
    ("composer.caption", "Control computer"),
    ("composer.caption.voice", "Talk or type"),
    ("composer.caption.starting", "Starting voice"),
    ("composer.instructions", "Instructions"),
    ("composer.send", "Send"),
    ("composer.speak", "Speak to Skydive"),
    ("composer.cancelVoice", "Cancel voice connection"),
    ("composer.resumeVoice", "Resume voice control"),
    ("composer.disconnectVoice", "Disconnect voice"),
    ("composer.stop", "Stop"),
    ("composer.stop.voice", "Stop the current action and stay connected"),
    ("composer.orb", "Expand task"),
    ("composer.orb.voice", "Open Talk or type"),
    ("composer.state.starting", "Starting"),
    ("composer.state.paused", "Paused"),
    ("composer.state.working", "Working"),
    ("composer.state.listening", "Listening"),
    ("composer.voiceTip", "Skydive is better with voice"),
    ("composer.voiceTip.detail", "Use your computer entirely hands-free."),
    ("composer.dismissNotice", "Dismiss notice"),
    ("composer.dismiss", "Close"),
    ("composer.dismiss.collapse", "Collapse · Skydive keeps running"),
    ("composer.allowCapture", "Allow Screen Recording"),
    ("composer.allowControl", "Allow Accessibility"),
    // Composer menu (Composer.swift contextMenu).
    ("menu.resumeCheckpoint", "Resume checkpoint on next task"),
    ("menu.resumeNotes", "Show previous task notes on next task"),
    ("menu.resumeUnexpected", "Last session ended unexpectedly · resume only if you choose"),
    ("menu.resumeShares", "Resuming can share {count} session history items"),
    ("menu.noRecentTasks", "No recent tasks to review"),
    ("menu.frameTokens", "Frame tokens · {input} in · {output} out"),
    ("menu.canvases", "Canvases"),
    ("menu.canvas.retained", "{title} · In memory"),
    ("menu.canvas.front", "Bring to Front"),
    ("menu.canvas.reopen", "Reopen"),
    ("menu.canvas.close", "Close"),
    ("menu.canvas.remove", "Remove"),
    ("menu.canvas.clear", "Clear All Canvases"),
    ("menu.previousTasks", "Previous tasks · local only"),
    ("menu.sessionTasks", "Session tasks"),
    ("menu.task", "{state} · {title}"),
    ("menu.recentPrompts", "Recent prompts"),
    ("menu.clearPrompts", "Clear prompts and session history"),
    ("menu.settings", "Settings…"),
    // Settings (OpenSkydiveApp.swift showSettings).
    ("settings.title", "OpenSkydive Settings"),
    ("settings.open", "Open Skydive"),
    ("settings.open.keys", "⌃Space"),
    ("settings.stop", "Stop Skydive"),
    ("settings.stop.keys", "⇧⌘. or Esc twice"),
    ("settings.reasoning", "Reasoning for new sessions"),
    ("settings.reasoning.low", "Low"),
    ("settings.reasoning.medium", "Medium"),
    ("settings.reasoning.high", "High"),
    ("settings.frameTelemetry", "Request frame token totals for new sessions"),
    ("settings.offerInk", "Offer freehand ink in new realtime sessions"),
    (
        "settings.offerInk.help",
        "When off, the drawing tools advertised to the service are canvas creation and listing.",
    ),
    ("settings.multiDisplay", "Share all displays with Skydive for this app run"),
    ("settings.includeUI", "Include OpenSkydive windows in realtime video"),
    (
        "settings.includeUI.help",
        "Shares the composer, settings, canvases and other OpenSkydive windows. Off at launch.",
    ),
    ("settings.compositeCursor", "Draw the system pointer into realtime video"),
    ("settings.compositeCursor.help", "Draw a single arrow instead of capturing the system and model pointers."),
    ("settings.rememberPrompts", "Keep prompts and session history in memory until quit"),
    (
        "settings.rememberPrompts.help",
        "Only an explicitly resumed checkpoint can send saved history items to the same account and service.",
    ),
    // Confirmation window (RealtimeConfirmation.swift).
    ("confirm.title", "Allow this action once?"),
    ("confirm.action", "“{action}”"),
    ("confirm.explanation", "Check the target inside the orange ring before allowing."),
    ("confirm.countdown", "Automatically deny in {seconds} s"),
    ("confirm.deny", "Deny"),
    ("confirm.approve", "Allow once"),
    // Notices (OpenSkydiveApp.swift RunState).
    ("notice.promptsFull", "Local prompt history is full."),
    ("notice.textTooLong", "任务文字请控制在 8192 字节以内。"),
    ("notice.draftInvalid", "已清除记录或账号已改变，请重新填写任务。"),
    ("notice.resumeInvalid", "续接记录已失效，请重新提交任务。"),
    ("notice.disconnected", "Skydive disconnected."),
    ("notice.confirmationInterrupted", "Confirmation interrupted."),
    ("notice.cancelledAfterConfirmation", "Action cancelled after confirmation."),
    ("notice.tasksUnavailable", "Could not refresh the task list."),
    ("notice.historyUnavailable", "No matching history is available for this session."),
    ("notice.safetyChecking", "Checking this action for safety"),
    ("notice.expired", "Skydive session expired."),
    ("notice.protocolError", "Skydive closed this session after a protocol error."),
    ("notice.serverClosed", "Skydive closed this session."),
    ("notice.sessionError", "Skydive session error."),
    ("composer.reconnectVoice", "Reconnect voice"),
    ("notice.targetChanged", "确认目标或动作已改变。"),
    ("notice.screenChanged", "屏幕已切换，请重新开始任务。"),
    ("notice.confirmationInvalid", "Confirmation is no longer valid."),
    ("notice.confirmationTimedOut", "Confirmation timed out."),
    ("notice.notApproved", "Action was not approved."),
    ("notice.screenChangedBeforeConfirmation", "Screen changed before confirmation."),
    ("notice.captureFailed", "无法启动采集。"),
    // The ChatGPT session and the signaling request (ChatGPTSession.swift, SkydiveRealtime.swift).
    ("notice.loginHelperMissing", "找不到可信的登录助手。请安装或更新 Codex 或 ChatGPT 桌面版。"),
    ("notice.apiKey", "当前使用 API 密钥。请改用 ChatGPT 账号登录。"),
    ("notice.signedOut", "请先在 Codex 或 ChatGPT 桌面版中登录 ChatGPT 账号。"),
    ("notice.noLoginSession", "ChatGPT 登录助手未返回会话。"),
    ("notice.noHttpResponse", "Skydive 信令未返回 HTTP 响应。"),
    ("notice.signalFailed", "信令请求失败。"),
    ("notice.invalidAnswer", "Skydive 返回了无效的 WebRTC answer。"),
    // Commands core failures (CommandCore.swift, RealtimeCommands.swift).
    ("failure.invalidBatch", "无效的操作批号。"),
    ("failure.missingBatch", "缺少中间的操作批次，已停止执行。"),
    ("failure.invalidUpdates", "收到无效的操作序列。"),
    ("failure.invalidCommandId", "操作缺少有效的命令 ID。"),
    ("failure.commandLimit", "当前会话已达到命令上限，请重新连接。"),
    ("failure.incompleteCommand", "缺少完整的操作指令，已停止执行。"),
    ("failure.tooManyPending", "待执行指令过多，已停止执行。"),
    ("failure.reviewStopped", "确认请求已失效，已停止执行。"),
    ("failure.invalidSafetyId", "安全检查没有有效标识，已停止执行。"),
    ("failure.tooManySafetyChecks", "并行安全检查过多，已停止执行。"),
    ("failure.invalidInputId", "无效的输入事件标识。"),
    ("failure.receiptBacklog", "会话回执积压，已断开。"),
    ("failure.unsupported", "暂不支持官方动作 {type}。"),
    ("failure.other", "命令核心拒绝了请求（{name}）。"),
    ("failure.badReply", "命令核心无法处理这个请求。"),
    ("failure.safetyBlocked", "操作未通过安全检查，任务已停止。"),
    ("failure.safetyIncomplete", "安全检查未完成，任务已停止。"),
    ("diagnostics.abnormal", "会话异常结束"),
    ("diagnostics.abnormalDetail", "会话异常结束：{message}"),
    ("diagnostics.send", "发送诊断"),
    ("diagnostics.sending", "正在发送诊断…"),
    ("diagnostics.sent", "已发送，编号 {id}"),
    ("diagnostics.failed.network", "诊断发送失败：无法连接服务器，可重试。"),
    ("diagnostics.failed.invalidReply", "诊断发送失败：服务器回复无效，可重试。"),
    ("diagnostics.failed.tooLarge", "诊断发送失败：报告超过大小上限。"),
    ("diagnostics.failed.rateLimited", "诊断发送失败：发送过于频繁，请一分钟后重试。"),
    ("diagnostics.failed.quotaExhausted", "诊断发送失败：今天的接收额度已用完，请稍后重试。"),
    ("diagnostics.failed.rejected", "诊断发送失败：服务器不接受这个版本的报告，请更新应用。"),
    ("diagnostics.failed.status", "诊断发送失败：服务器返回 {status}，可重试。"),
    // Windows only: controls and states the macOS client has no counterpart for.
    ("windows.consent", "{host} will see and control the selected screen."),
    ("windows.consent.resume", "Starting sends the previous checkpoint to {host}."),
    ("windows.consent.unexpected", "Last session ended unexpectedly. Starting sends the previous checkpoint only if you chose Resume."),
    ("windows.display", "Display {number} · {width}×{height}"),
    ("windows.display.primary", "Display {number} · {width}×{height} · Primary"),
    ("windows.voicePaused", "Stopped · Still connected with the microphone off · Click ▶ to resume voice control"),
    ("windows.close", "Close"),
    ("windows.collapse", "Collapse · Skydive keeps running"),
    ("windows.copyError", "Copy error"),
    ("windows.copied", "Copied"),
    ("windows.clipboardBusy", "Clipboard busy. Try again."),
    ("windows.connecting", "Connecting · Press Esc twice to stop"),
    ("windows.sharing", "Sharing display {number} · {microphone} · Press Esc twice to stop"),
    ("windows.microphone.on", "Microphone on"),
    ("windows.microphone.off", "Microphone off"),
    ("windows.open.keys", "Ctrl+Alt+Space"),
    ("windows.stop.keys", "Ctrl+Shift+. or Esc twice"),
    ("windows.shortcut.heading", "Press Ctrl+Alt+Space to open Skydive"),
    ("windows.shortcut.keys", "Ctrl Alt Space"),
    ("windows.microphone.denied", "Allow desktop apps to use the microphone in Windows Settings to talk."),
    (
        "windows.microphone.detail",
        "Windows does not ask for microphone access. Turn on Microphone access and Let desktop apps access your microphone in Settings > Privacy & security > Microphone.",
    ),
    ("windows.microphone.settings", "Open Microphone Settings"),
    // The client's own error notices are Chinese, as on macOS (`CLIENT_ERRORS`).
    ("windows.timedOut", "合成测试已超时。"),
    ("windows.noFirstFrame", "原生编码器没有产出首帧。"),
    ("windows.videoStalled", "视频源停止响应。"),
    ("windows.videoClosed", "视频源已关闭。"),
    ("windows.signal", "请把 SKYDIVE_SIGNAL 设为可信的 HTTPS 或本机信令地址。"),
];

/// The text for `id`, or `None` for an unknown id.
pub fn lookup(id: &str) -> Option<&'static str> {
    COPY.iter().find(|(key, _)| *key == id).map(|(_, text)| *text)
}

/// Fills `{name}` from `args` (strings as is, numbers and booleans as JSON).
pub fn fill(template: &str, args: &Map<String, Value>) -> String {
    let mut text = String::with_capacity(template.len());
    let mut rest = template;
    while let Some(start) = rest.find('{') {
        text.push_str(&rest[..start]);
        let after = &rest[start + 1..];
        match after.find('}').map(|end| (&after[..end], end)) {
            Some((name, end)) if args.contains_key(name) => {
                match &args[name] {
                    Value::String(value) => text.push_str(value),
                    other => text.push_str(&other.to_string()),
                }
                rest = &after[end + 1..];
            }
            _ => {
                text.push('{');
                rest = after;
            }
        }
    }
    text.push_str(rest);
    text
}

/// `lookup` then `fill`; panics on an unknown id, which only core code passes.
pub fn text(id: &str, args: &[(&str, Value)]) -> String {
    let template = lookup(id).unwrap_or_else(|| panic!("unknown copy id {id}"));
    let map: Map<String, Value> = args.iter().map(|(key, value)| ((*key).to_owned(), value.clone())).collect();
    fill(template, &map)
}

/// The first `count` grapheme clusters, like Swift `String.prefix(count)`.
pub fn prefix(text: &str, count: usize) -> String {
    use unicode_segmentation::UnicodeSegmentation;
    text.graphemes(true).take(count).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn ids_are_unique_and_placeholders_fill() {
        let mut ids: Vec<_> = COPY.iter().map(|(id, _)| *id).collect();
        ids.sort_unstable();
        ids.dedup();
        assert_eq!(ids.len(), COPY.len());
        assert_eq!(
            text("menu.frameTokens", &[("input", json!(12)), ("output", json!(3))]),
            "Frame tokens · 12 in · 3 out"
        );
        assert_eq!(text("setup.microphone.heading", &[]), "Click {mic} to use Skydive with voice");
        assert_eq!(prefix("e\u{301}abc", 2), "e\u{301}a");
    }

    #[test]
    fn interface_is_english_and_errors_follow_macos() {
        let chinese = |text: &str| text.chars().any(|c| ('\u{4e00}'..='\u{9fff}').contains(&c));
        for (id, text) in COPY {
            let error = id.starts_with("failure.") || id.starts_with("diagnostics.") || CLIENT_ERRORS.contains(id);
            assert_eq!(chinese(text), error, "{id}: {text}");
        }
        assert!(CLIENT_ERRORS.iter().all(|id| lookup(id).is_some()));
    }
}
