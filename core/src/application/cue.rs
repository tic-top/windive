use serde::Serialize;

use super::Voice;

const MICROPHONE_DELAY: f64 = 0.25;

#[derive(Clone, Copy, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Sound {
    Start,
    End,
}

#[derive(Clone, Copy, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Cue {
    sound: Sound,
    microphone_delay: f64,
}

pub(super) const START: Cue = Cue { sound: Sound::Start, microphone_delay: MICROPHONE_DELAY };
pub(super) const END: Cue = Cue { sound: Sound::End, microphone_delay: 0.0 };

pub(super) fn ending(voice: Voice, source: &str) -> Option<Cue> {
    let audible = match source {
        "StopButton" | "StopShortcut" | "TrayStop" | "TaskFinished" | "DisplayChanged" => voice != Voice::Off,
        "VoiceDisconnect" => matches!(voice, Voice::Listening | Voice::Paused),
        _ => false,
    };
    audible.then_some(END)
}
