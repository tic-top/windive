# Composer motion: evidence and chosen divergences

`src/composer_motion.rs` holds the submit motion, the fold spring and the button
highlight as functions of elapsed time. The plain C functions are in
`src/ffi_composer_motion.rs`, and both clients call them. The baseline is the
original Mac app, build 1002610, recorded in
macOS baseline. The user decided on 2026-12-22 that both
clients follow it.

## Taken from the original

| Topic | Behaviour |
|---|---|
| Submit press | The header shrinks to 0.96 about its bottom edge at 225 ms and is back at 362.5 ms |
| Submit bounce | The activity pill shrinks to 0.91 about its centre and drops 2.5 pt at 262.5 ms, swings back and rests at 700 ms |
| Trigger | A submit the client accepted locally. An empty or refused submit moves nothing. A new submit starts over |
| Highlight | 0.36 at once when pressed, 0.12 on hover, 0 otherwise or when disabled, ease-out over 0.2 s, in the button's ink |
| Fold | Damping fraction 0.72011, response 0.48 to collapse and 0.42 to expand, width overshoot limited to 4.5 pt folded and 5 pt expanded |
| Reduced motion | Every change is immediate |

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
