# NetWasm builds of the VT engine

[NetWasm](https://www.netwasm.com/) compiles C# ahead of time to standalone
WebAssembly, with its own runtime and garbage collector. It needs no CLR,
Mono runtime or `dotnet.js`. Devolutions Terminal uses it to ship
`Devolutions.Terminal.Core`, the VT parser, text buffer and terminal engine,
as two small Wasm artifacts:

| Project | Output | Use it for |
| --- | --- | --- |
| `src/Devolutions.Terminal.NetWasm` | `dt-vt`, a WASI 0.3 command component (about 1.2 MB) | Rendering a VT byte stream or asciicast recording to text or JSON in any WASI 0.3 host (Wasmtime, Spin, wasmCloud, Node.js) |
| `src/Devolutions.Terminal.NetWasm.Js` | `dt-vt-module`, a JavaScript module (about 1 MB) | Embedding the terminal engine in a web page or Node.js process |

Both compile the unmodified Core project. Nothing in Core is NetWasm-specific.

These builds cover the engine only. The Avalonia UI cannot run on NetWasm:
NetWasm has no managed threads and no broad reflection. The full browser UI
remains the Mono-based host described in [browser.md](browser.md).

## Build

There is no workload to install. NuGet restores `NetWasm.Sdk`, the `nwc`
compiler and a pinned Node.js. This requires .NET SDK 10.0.303 or newer; the
repository's `global.json` already selects one.

```powershell
dotnet build Devolutions.Terminal.NetWasm.slnx -c Release
dotnet publish src/Devolutions.Terminal.NetWasm -c Release -o artifacts/netwasm/dt-vt
dotnet publish src/Devolutions.Terminal.NetWasm.Js -c Release -o artifacts/netwasm/dt-vt-module
```

The projects are kept out of `Devolutions.Terminal.slnx`, as the browser host
is. A default `dotnet build` or `dotnet test` does not download the NetWasm
toolchain (about 90 MB). NetWasm is pre-1.0, so the SDK version is pinned in
each project's `Sdk="NetWasm.Sdk/<version>"` attribute.

## dt-vt (WASI command)

```text
dt-vt [--cols N] [--rows N] [--history N] [--scrollback] [--cast] [--format text|json] [file]
```

`dt-vt` reads standard input, or the given file, and feeds it to
`TerminalEngine`. It then prints the final screen. Use `--scrollback` to add
history. With `--cast`, the input is an asciicast v2 or v3 recording: its
output events are replayed at the recording's size, unless `--cols` or
`--rows` overrides it. `--format json` prints the following:

```json
{"columns":20,"rows":4,"title":"my title","workingDirectory":null,
 "alternateBuffer":false,"historyCount":0,
 "cursor":{"row":1,"column":3,"visible":true},
 "modes":{"applicationCursorKeys":false,"bracketedPaste":false,"mouseTracking":false,
          "sgrMouse":false,"autoWrap":true,"insertMode":false,"reverseVideo":false},
 "lines":[{"text":"hello world","wrapped":false}, ...]}
```

Exit codes are 0 for success, 1 for unreadable input or an invalid recording,
and 2 for bad arguments.

Run it with NetWasm's launcher or any WASI 0.3 host:

```powershell
Get-Content -AsByteStream session.log | node artifacts/netwasm/dt-vt/netwasm.host.mjs --cols 120 --rows 40
node artifacts/netwasm/dt-vt/netwasm.host.mjs --dir ./recordings::/in --cast /in/demo.cast
wasmtime run -Wcomponent-model-async -Sp3 --dir ./recordings::/in artifacts/netwasm/dt-vt/dt-vt.wasm --cast /in/demo.cast
```

Files are reachable only in directories granted with `--dir`.

> **Known issue (NetWasm 0.15.2, Windows):** the Node.js launcher maps granted
> directories to `/c/...` guest paths, then refuses every file open, even
> inside its own working directory. Pipe input through standard input on
> Windows. File input is tested on Linux only.

The launcher needs Node.js 24.15 or newer. The SDK's own copy is recorded as
`hostExecutablePath` in
`src/Devolutions.Terminal.NetWasm/bin/<Configuration>/net10.0-netwasm/dt-vt.netwasm.execution.json`.

## dt-vt-module (JavaScript)

The module is published for both `page` and `node` hosts:
`browser/dt-vt-module.mjs` for pages and `browser/dt-vt-module.node.mjs` for
Node.js. The generated `.d.mts` files carry the TypeScript declarations.

```js
import { open } from "./browser/dt-vt-module.mjs";

const vt = await open();
const term = vt.vtCreate(80, 24, 1000);          // columns, rows, scrollback
vt.vtFeed(term, bytesFromPty);                   // Uint8Array
vt.vtFeedText(term, "\x1b]0;title\x07hello");     // string, sent as UTF-8
const screen = JSON.parse(vt.vtSnapshot(term, false));
const text = vt.vtText(term, /* includeHistory */ true);
const replies = vt.vtTakeResponses(term);        // DA/DSR/... bytes for the app
vt.vtResize(term, 100, 30);
vt.vtDispose(term);
await vt.close();
```

| Export | Description |
| --- | --- |
| `vtCreate(columns, rows, historySize)` | Creates a terminal and returns its integer handle. Columns are 1–2000, rows 1–1000, history 0–1,000,000. |
| `vtFeed(handle, Uint8Array)` / `vtFeedText(handle, string)` | Feeds application output. |
| `vtResize(handle, columns, rows)` | Resizes the screen. |
| `vtText(handle, includeHistory)` | Returns the screen as plain text. |
| `vtSnapshot(handle, includeHistory)` | Returns the JSON shape that `dt-vt --format json` prints. |
| `vtTitle(handle)` | Returns the current OSC 0/2 title. |
| `vtTakeResponses(handle)` | Returns and clears the bytes the terminal would write back to the application. |
| `vtTakeBellCount(handle)` | Returns and clears the BEL count. |
| `vtDispose(handle)` | Frees the terminal. Disposing a handle twice is a no-op. |

An invalid handle or size throws. Every `open()` is an independent instance,
and calls are synchronous on the page's thread.

## Tests

```powershell
scripts/Test-NetWasm.ps1
```

The script publishes both projects. It runs `dt-vt` cases through the launcher
(text, JSON, wide glyphs, scrollback, asciicast, error paths), then runs
`tests/Devolutions.Terminal.NetWasm.Tests/vt-module.test.mjs` with `node --test`.
The CI `netwasm` job runs it on Ubuntu and uploads `artifacts/netwasm`.
