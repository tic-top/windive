# Frame layout fixtures

`offsets.json` holds rows for the plain C function `skydive_frame_prefix_offset`
(`src/ffi_frame.rs`, `src/frame.rs` `prefix_offset`): where the STIME/SVIEW
SEIs from `skydive_frame_prefix` go in one Annex B access unit. H.264
(7.4.1.2.3) puts an access unit delimiter (NAL type 9) before any SEI. Media
Foundation starts every access unit with one, VideoToolbox emits none, so the
prefix goes after a leading delimiter and at byte 0 otherwise.

Each case is `{"label", "unit", "offset"}`. `unit` is the access unit in hex,
with spaces between NAL units for reading only (strip them before decoding);
`""` is an empty buffer, passed as a non-NULL pointer with size 0. `offset` is
the return value: the byte offset, or -1 when the leading delimiter has no NAL
unit after it.

The Rust core (`tests/frame_fixtures.rs`), Swift (`OpenSkydive --mac-probe`,
`ExternalScreenEncoder.probeTiming`) and .NET (`tests/WindowsInspection`) call
the C function with every row and must get the same offset. The rows are
written by hand.
