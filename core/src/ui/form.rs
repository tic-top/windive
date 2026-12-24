#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Form {
    #[default]
    Collapsed,
    Expanded,
    Orb,
}

impl Form {
    pub fn name(self) -> &'static str {
        match self {
            Form::Collapsed => "collapsed",
            Form::Expanded => "expanded",
            Form::Orb => "orb",
        }
    }

    pub fn parse(name: &str) -> Option<Form> {
        [Form::Collapsed, Form::Expanded, Form::Orb].into_iter().find(|form| form.name() == name)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Event {
    Synchronize,
    OutsidePress,
    OrbPress,
    Collapse,
    ShowVoice,
    LeaveInput,
}

impl Event {
    pub const ALL: [Event; 6] = [
        Event::Synchronize,
        Event::OutsidePress,
        Event::OrbPress,
        Event::Collapse,
        Event::ShowVoice,
        Event::LeaveInput,
    ];

    pub fn name(self) -> &'static str {
        match self {
            Event::Synchronize => "synchronize",
            Event::OutsidePress => "outsidePress",
            Event::OrbPress => "orbPress",
            Event::Collapse => "collapse",
            Event::ShowVoice => "showVoice",
            Event::LeaveInput => "leaveInput",
        }
    }

    pub fn parse(name: &str) -> Option<Event> {
        Event::ALL.into_iter().find(|event| event.name() == name)
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Inputs {
    pub expands_text: bool,
    pub can_fold_voice: bool,
    pub holds_expanded_text: bool,
    pub keeps_voice_orb: bool,
}

pub fn next(form: Form, event: Event, inputs: Inputs) -> Form {
    let synchronizing = matches!(event, Event::Synchronize | Event::LeaveInput);
    if event == Event::Collapse {
        Form::Collapsed
    } else if event == Event::ShowVoice || (synchronizing && form == Form::Orb && inputs.keeps_voice_orb) {
        Form::Orb
    } else if inputs.expands_text || (synchronizing && form == Form::Expanded && inputs.holds_expanded_text) {
        Form::Expanded
    } else if inputs.can_fold_voice && (event == Event::OutsidePress || (synchronizing && form == Form::Orb)) {
        Form::Orb
    } else {
        Form::Collapsed
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Microphone {
    #[default]
    Off,
    Starting,
    Listening,
    Muted,
}

#[derive(Clone, Copy, Debug, Default)]
pub struct Voice {
    pub enabled: bool,
    pub status: Microphone,
    pub connecting: bool,
    pub reconnecting: bool,
}

impl Voice {
    pub fn of(on: bool, starting: bool, muted: bool, replacing: bool) -> Voice {
        let reconnecting = on && replacing;
        let status = match () {
            _ if starting => Microphone::Starting,
            _ if !on => Microphone::Off,
            _ if muted => Microphone::Muted,
            _ if reconnecting => Microphone::Starting,
            _ => Microphone::Listening,
        };
        Voice { enabled: on || starting, status, connecting: starting || reconnecting, reconnecting }
    }

    pub fn joining(self) -> bool {
        self.status == Microphone::Starting || self.connecting
    }
}

#[derive(Clone, Copy, Debug, Default)]
pub struct Situation {
    pub text_empty: bool,
    pub fits_one_line: bool,
    pub text_is_collapsed: bool,
    pub contraction_held: bool,
    pub checking_safety: bool,
    pub work_reconnecting: bool,
    pub slow_connection: bool,
    pub voice: Voice,
}

pub fn inputs(form: Form, state: Situation) -> Inputs {
    let voice = state.voice;
    let orb = form == Form::Orb;
    let listening = voice.status == Microphone::Listening;
    let starting = voice.status == Microphone::Starting;
    let can = voice.enabled
        && voice.status != Microphone::Muted
        && state.text_empty
        && (!state.checking_safety || orb);
    let connected = listening && !voice.connecting;
    let folds = connected || ((starting || listening) && orb);
    Inputs {
        expands_text: !state.text_empty && !state.fits_one_line && !state.text_is_collapsed,
        can_fold_voice: can && !state.slow_connection && folds,
        holds_expanded_text: state.contraction_held && !state.text_is_collapsed,
        keeps_voice_orb: can
            && ((voice.reconnecting && voice.joining())
                || state.work_reconnecting
                || (state.slow_connection && folds)),
    }
}
