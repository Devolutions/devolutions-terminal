# ADR 0007: Ship the VT engine as NetWasm WebAssembly

## Status

Accepted.

## Context

The browser host ([ADR 0006](0006-browser-wasm.md)) runs the full Avalonia
stack on Mono WebAssembly. The download is large, and the host needs the
`wasm-tools` workload. Many consumers need only the engine: headless
rendering of recordings and logs, server-side snapshots, or a web page that
draws its own UI. [NetWasm](https://www.netwasm.com/) compiles C# to small,
standalone Wasm without a CLR. It produces WASI 0.3 components and JavaScript
modules.

## Decision

- Compile the unmodified `Devolutions.Terminal.Core` project with NetWasm, in
  two projects:
  - `Devolutions.Terminal.NetWasm` builds `dt-vt`, a WASI command that turns
    a VT stream or asciicast recording into text or JSON.
  - `Devolutions.Terminal.NetWasm.Js` builds `dt-vt-module`, a page and
    Node.js module that exposes a handle-based engine API through
    `[JSExport]`.
- Keep the Avalonia UI on Mono WebAssembly. NetWasm has no managed threads
  and no broad reflection.
- Pin the pre-1.0 SDK version in each project's `Sdk` attribute.
- Keep both projects out of `Devolutions.Terminal.slnx`, in
  `Devolutions.Terminal.NetWasm.slnx`, so the default build never downloads
  the NetWasm toolchain.
- Serialize snapshots with `Utf8JsonWriter` rather than reflection-based
  `JsonSerializer`. NetWasm compiles a closed world, so reflection-based
  serialization is unavailable.

## Consequences

- Core must stay free of APIs that NetWasm lacks (threads, `Process`, broad
  reflection) on the code paths `TerminalEngine` reaches. Breaking this fails
  the CI `netwasm` job.
- SDK upgrades are explicit. NetWasm 0.x may change its output layout or
  generated JavaScript.
- `dt-vt` file input does not work on Windows with NetWasm 0.15.2's launcher,
  which is an upstream bug. Standard input works on every host.
