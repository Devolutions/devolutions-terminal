// Node.js tests for the NetWasm-compiled VT engine JavaScript module.
// Run through scripts/Test-NetWasm.ps1, which publishes the module and sets
// DTERM_NETWASM_MODULE to the generated dt-vt-module.node.mjs.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { pathToFileURL } from "node:url";

const modulePath = process.env.DTERM_NETWASM_MODULE;
if (!modulePath) {
  throw new Error("Set DTERM_NETWASM_MODULE to the published dt-vt-module.node.mjs.");
}

let vt;
// Exceptions that leave an export are reported on stderr; keep them out of
// the test output (the negative tests below raise some on purpose).
const stderr = [];

before(async () => {
  const { open } = await import(pathToFileURL(modulePath).href);
  vt = await open({ stderr: line => stderr.push(line) });
});

after(async () => {
  await vt?.close();
});

const encoder = new TextEncoder();
const decoder = new TextDecoder();

test("renders text with SGR and cursor movement", () => {
  const t = vt.vtCreate(20, 4, 100);
  try {
    vt.vtFeed(t, encoder.encode("hello \x1b[31mworld\x1b[0m\r\nabc\x1b[2;2Hxy"));
    assert.equal(vt.vtText(t, false), "hello world\naxy\n\n");
    const snapshot = JSON.parse(vt.vtSnapshot(t, false));
    assert.equal(snapshot.columns, 20);
    assert.equal(snapshot.rows, 4);
    assert.deepEqual(snapshot.cursor, { row: 1, column: 3, visible: true });
    assert.equal(snapshot.lines[0].text, "hello world");
  } finally {
    vt.vtDispose(t);
  }
});

test("tracks the OSC 0 window title", () => {
  const t = vt.vtCreate(10, 2, 0);
  try {
    vt.vtFeedText(t, "\x1b]0;dt on wasm\x07");
    assert.equal(vt.vtTitle(t), "dt on wasm");
  } finally {
    vt.vtDispose(t);
  }
});

test("answers a cursor position report", () => {
  const t = vt.vtCreate(10, 3, 0);
  try {
    vt.vtFeedText(t, "\x1b[2;5H\x1b[6n");
    assert.equal(decoder.decode(vt.vtTakeResponses(t)), "\x1b[2;5R");
    assert.equal(vt.vtTakeResponses(t).length, 0);
  } finally {
    vt.vtDispose(t);
  }
});

test("counts bells", () => {
  const t = vt.vtCreate(10, 2, 0);
  try {
    vt.vtFeedText(t, "a\x07b\x07");
    assert.equal(vt.vtTakeBellCount(t), 2);
    assert.equal(vt.vtTakeBellCount(t), 0);
  } finally {
    vt.vtDispose(t);
  }
});

test("keeps scrollback and resizes", () => {
  const t = vt.vtCreate(8, 2, 10);
  try {
    vt.vtFeedText(t, "one\r\ntwo\r\nthree");
    assert.equal(vt.vtText(t, false), "two\nthree");
    assert.equal(vt.vtText(t, true), "one\ntwo\nthree");
    vt.vtResize(t, 12, 3);
    const snapshot = JSON.parse(vt.vtSnapshot(t, false));
    assert.equal(snapshot.columns, 12);
    assert.equal(snapshot.rows, 3);
  } finally {
    vt.vtDispose(t);
  }
});

test("rejects unknown handles and invalid sizes", () => {
  assert.throws(() => vt.vtText(987654, false));
  assert.throws(() => vt.vtCreate(0, 24, 0));
  const t = vt.vtCreate(4, 1, 0);
  vt.vtDispose(t);
  vt.vtDispose(t); // disposing twice is a no-op
  assert.throws(() => vt.vtFeedText(t, "x"));
});
