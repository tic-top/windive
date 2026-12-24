# Glass fixtures

`glass.json` replays the functions of `src/ffi_glass.rs` in the Rust core
(`tests/glass_fixtures.rs`), Swift (`OpenSkydive --mac-probe composer-stage`) and .NET
(`tests/WindowsUI`). A row names a function in `call`, its arguments in `in` and its result
in `out`. Every number is the IEEE-754 bit pattern of a double. On Apple platforms it must
match bit for bit. Elsewhere it may be off by `64 × ulp(max(|expected|, 64))`, because
`exp`, `sin` and `cos` come from another libm.

- `contour`: the first number is the count of points, then every seventh point.
- `replacement`, `progress`: the first nine arguments are the frame to start from, then the
  size to reach and the progress or the elapsed time.
- `blossom`: the rows are frames of one orb, so they must run in order.

`cargo test --test glass_fixtures -- --ignored regenerate` writes the file from the core.
The values are therefore ours.
