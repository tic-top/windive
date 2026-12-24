#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Scope {
    Pointer,
    Button,
    Keyboard,
    Drawing,
    Passive,
    Everything,
}

impl Scope {
    pub const ALL: [Self; 6] =
        [Self::Pointer, Self::Button, Self::Keyboard, Self::Drawing, Self::Passive, Self::Everything];

    pub fn of(kind: &str) -> Self {
        match kind {
            "computer.move" | "computer.angle" | "computer.scroll" => Self::Pointer,
            "computer.click" | "computer.drag" => Self::Button,
            "computer.press" | "computer.hotkey" | "computer.hold" | "computer.text" | "computer.type" => Self::Keyboard,
            "computer.ink" | "computer.label" | "computer.line" | "computer.polyline" | "computer.arc" | "computer.box"
            | "computer.rect" | "computer.circle" | "computer.fill" | "computer.platter" | "computer.canvas"
            | "computer.canvas.list" | "computer.annotations.clear" => Self::Drawing,
            "computer.sleep" | "computer.wait" | "computer.release" | "computer.stop" | "computer.hangup"
            | "computer.confirm.cancel" | "computer.task.activate" | "computer.task.dismiss" | "computer.task.finish" => {
                Self::Passive
            }
            _ => Self::Everything,
        }
    }

    pub fn is_input(self) -> bool {
        match self {
            Self::Pointer | Self::Button | Self::Keyboard | Self::Everything => true,
            Self::Drawing | Self::Passive => false,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Activity {
    Pointer = 1,
    Keyboard = 2,
    Click = 3,
}

impl Activity {
    pub const ALL: [Self; 3] = [Self::Pointer, Self::Keyboard, Self::Click];

    pub fn from_raw(raw: i64) -> Option<Self> {
        Self::ALL.into_iter().find(|activity| *activity as i64 == raw)
    }

    pub fn index(self) -> usize {
        self as usize - 1
    }

    pub fn conflicts(self, scope: Scope) -> bool {
        match scope {
            Scope::Drawing => false,
            Scope::Pointer | Scope::Button | Scope::Everything => true,
            Scope::Keyboard => self != Self::Pointer,
            Scope::Passive => self == Self::Click,
        }
    }

    pub fn releases_keys(self) -> bool {
        self != Self::Pointer
    }
}
