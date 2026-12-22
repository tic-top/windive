# Composer motion: evidence and chosen divergences

`src/composer_motion.rs` holds the submit motion, the fold spring, the button
highlight, the orb's turn and the title shimmer as functions of elapsed time. The
plain C functions are in `src/ffi_composer_motion.rs`, and both clients call them.
`src/application/cue.rs` holds the voice cues: the session state machine returns the
cue of each transition as `voiceCue`. The baseline is the original Mac app, build
1002610, recorded in macOS baseline. The user decided on 2026-12-22 that both
clients follow it.

## Taken from the original

| Topic | Behaviour |
|---|---|
| Submit press | The header shrinks to 0.96 about its bottom edge at 225 ms and is back at 362.5 ms |
| Submit bounce | The activity pill shrinks to 0.91 about its centre and drops 2.5 pt at 262.5 ms, swings back and rests at 700 ms |
| Trigger | A submit the client accepted locally. An empty or refused submit moves nothing. A new submit starts over |
| Highlight | 0.36 at once when pressed, 0.12 on hover, 0 otherwise or when disabled, ease-out over 0.2 s, in the button's ink |
| Fold | Damping fraction 0.72011, response 0.48 to collapse and 0.42 to expand, width overshoot limited to 4.5 pt folded and 5 pt expanded |
| Orb turn | While work runs the orb turns clockwise at 0.1173 rad/s, about 54 s a turn. When work ends it settles on the nearest sixth of a turn with smoothstep, over at least 0.35 s |
| Title shimmer | A band at 0.42 opacity crosses the activity title in 2.4 s, then rests for 1.2 s. The band is 0.8 of the title's width, and the phase comes from the clock. Task titles and the generic "Working" shimmer. "Paused" and the voice captions do not |
| Start cue | 0.700 s. It plays once the session is connected, never before, and again on unmute and on a new connection |
| Microphone | Nothing is recorded or kept while connecting. The microphone opens 250 ms after the start cue. "Listening" shows from the cue on |
| End cue | 0.749 s. It plays on mute and whenever the user or the model ends a session with voice, also while muted. Stop plays it while voice is still connecting. Cancelling voice with its own button at that point is silent. The original's "Done" while muted is silent too; we have no such action |
| No cue | Refused permission, a failed start, a lost connection, a server error, quitting, and typing in the composer |
| Interface sounds | The cues follow the system's own setting |
| Reduced motion | Every change is immediate, the orb stays upright and the title does not shimmer |

## Chosen divergences

These are choices, not evidence.

| Choice | Reason |
|---|---|
| The header is the 240 pt capsule and the orb it collapses into. The pill is the 27 pt compact pill | The original keeps a separate header and activity pill. These are the closest parts of our layout |
| Every accepted submit uses the pill timing | The original picks one of three animations by state, and only the pill one was read in full. Our compact form always has a pill |
| The capsule folds to a circle as wide as it is high. While closing it also slides 9 pt down to the orb's centre | Our orb is 54 pt and is drawn whole at once, so the closing capsule must end hidden behind it. A collapse that interrupts an expansion can therefore step down by up to 9 pt |
| The outgoing form disappears at once and the incoming form carries the motion | On Windows the two forms are separate windows, for focus. macOS does the same so both clients look alike |
| The field-width spring (stiffness 280, damping 38) is not implemented | Our field changes width only when the setup's voice tip opens or closes |
| `blend_duration` reaches SwiftUI only | It blends the response when SwiftUI retargets a spring. The core keeps position and velocity and switches the response at once |
| macOS lets SwiftUI interpolate the fold and the highlight, with parameters from the core | SwiftUI retargets its own springs, and nothing runs once they settle |
| Windows shrinks outlines, not text. The pill's label and buttons only move down | WinForms controls cannot scale their content |
| Windows clips the 5 pt overshoot of an opening capsule | The capsule's controls would have to move on every frame |
| Windows keeps the hover highlight on a focused button | It is the only keyboard focus cue there |
| The compact highlight is a 16 pt circle | The original's compact corner radius reads as 0 and its final shape is not confirmed |
| Stop and the hover × keep their own look | The original gives them separate button types |
| The flower turns at the orb's rate. The original's 6 s spinner is not implemented | The 6 s turn belongs to a separate 28 pt flower that lands from the glass drop and stands in for the pill. We have no such element, so its landing is left out too |
| Orb and title move while `compact.active` is true: work is running, commands are not suppressed and voice is not starting | One rule for both. It gives the same titles a shimmer as the original's flag |
| The orb's gradient, its pointer glyph and the macOS click shape do not turn | The glyph must stay upright |
| Repeating motion draws about 30 times a second | The original's shimmer does. Its orb steps at 60, which at this speed is not visible |
| A hidden composer, or one macOS reports as fully covered, draws nothing. Shown again, the orb starts upright | The motion must cost nothing while nobody sees it |
| On Windows the shimmer is the pill's colour painted over the label | WinForms text has no mask. The pill is opaque, so the result is the same colour |
| The cues are our own, written by `tools/voice-cues.mjs`. Only their lengths come from the original | The original's sounds are its assets |
| Stop pauses a voice session, and Resume continues it. They play the end and start cue | The original mutes and unmutes instead. These are our closest actions |
| A display change that ends the session plays the end cue | The closest case in the original is a failed screen switch, which does |
| Refusing a confirmation, or changing a setting that restarts capture, ends the session without a cue | We found no matching end of session in the original |
| On Windows, stopping while the login is still being read is silent | The core session starts after the login there. On macOS it starts before |
| The end cue plays after the microphone has closed | The original asks for the cue first and closes the microphone right after. Its order on the speakers was not measured. Ours cannot be recorded |

## Voice cue and the microphone

Neither client cancels echo: macOS records from a plain `AVAudioEngine` input tap and
Windows from `waveIn`. The original does not either (see the evidence file). Neither
client captures system audio, so the microphone is the only way in.

`VoiceCues` owns the microphone on both platforms. A start cue holds back its opening
for 250 ms and an end cue closes it first, so a caller cannot get the order wrong.
Focus, pause and stop cancel an opening that is still pending.

The start cue lasts longer than the 250 ms, so its end sounds while the microphone is
open. Our notes are over after 205 ms. What remains peaks at 0.12 % of full scale,
about -58 dBFS. A Bluetooth speaker can delay the louder part past the 250 ms. No real
speaker and microphone have been measured.

macOS plays the cue with `AudioServicesPlaySystemSound`, which follows "Play user
interface sound effects" and the alert volume. Windows plays it with `PlaySound` and
`SND_SYSTEM`, at the volume of system sounds, and stays silent when the sound scheme is
"No Sounds".

## Own windows in the video

With "Include OpenSkydive windows in realtime video" on, a visible pill that turns or
shimmers changes the screen, so an otherwise still screen can produce extra frames
while work runs. This is inferred from the capture filter and was not measured. The
option is off by default here. The original includes its own windows by default, through
the same kind of filter. Whether it holds such frames
back was not established.

## Windows hosting

The compact form is a separate window that never activates, so Windows can return
focus to the previous app. It is shown only after the sharing policy is applied.

The compact window is always 246 × 81 pt. Its region follows the orb, the pill and
the closing capsule, so the rest passes clicks through and folding never resizes or
moves the window. Notices and the model's pointer use the visible face, not the
window bounds. The model's clicks stay off the whole capsule while it opens and hide the compact
window while it closes. A user's click on a part of the capsule that has not opened
yet reaches the app behind it, for about 0.2 seconds.
`MotionClock.ProbeTime` fixes the clock and stops the timers for the window probe.
`MotionClock.ProbeLive` runs the real timers in it.
