import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createVoice } from "./voice";
import { synthesize } from "./native";

vi.mock("./native", () => ({ synthesize: vi.fn(), call: vi.fn() }));

// Keep a render in flight until its own signal aborts. This exercises real
// scheduling and cancellation without a device or a speech endpoint.
const render = vi.mocked(synthesize);
let voice: ReturnType<typeof createVoice>;
beforeEach(() => {
  vi.stubGlobal("navigator", {});
  vi.stubGlobal("AudioContext", class {
    state = "running";
    async resume() {}
    async close() {}
  });
  render.mockImplementation((_text, _preset, signal) =>
    new Promise<never>((_, reject) => signal.addEventListener("abort", () => reject(signal.reason), { once: true })));
  voice = createVoice(vi.fn());
  voice.configure({ voice: "serena", style: "natural", rate: 1.2 });
});
afterEach(() => {
  voice.close();
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

describe("step narration and final answers", () => {
  it("cancels only the matching narration and drops stale queued steps", async () => {
    voice.step(1, "第一组已展开。");
    voice.step(1, "第二组已展开。");
    await Promise.resolve();
    const first = render.mock.calls[0][2];
    voice.cancelStep(2);
    expect(first.aborted).toBe(false);
    voice.cancelStep(1);
    expect(first.aborted).toBe(true);
    voice.say(1, "共七项。", true);
    await Promise.resolve();
    voice.cancelStep(1);
    expect(render.mock.calls.map(([s]) => s)).toEqual(["第一组已展开。", "共七项。"]);
    expect(render.mock.calls[1][2].aborted).toBe(false);
  });

  it("never buries a failure under progress narration", async () => {
    voice.step(1, "正在核对。");
    await Promise.resolve();
    voice.say(1, "请先确认操作目标。", true);
    await Promise.resolve();
    expect(render.mock.calls[0][2].aborted).toBe(true);
    expect(render.mock.calls[1][0]).toBe("请先确认操作目标。");
    expect(render.mock.calls[1][2].aborted).toBe(false);
  });

  it("keeps a side question audible through a late quiet action and feedback changes", async () => {
    voice.expect(2);
    voice.step(1, "旧步骤。");
    voice.say(2, "八。", false);
    await Promise.resolve();
    voice.cancelStep(1);
    voice.quiet(1);
    voice.say(2, "八。", true);
    voice.step(1, "下一步。");
    await Promise.resolve();
    expect(render.mock.calls.map(([s]) => s)).toEqual(["八。"]);
    expect(render.mock.calls[0][2].aborted).toBe(false);
  });

  it("resolves a silent turn without swallowing an independent result", async () => {
    voice.expect(2);
    voice.say(1, "还需要确认一项。", true);
    await Promise.resolve();
    expect(render).not.toHaveBeenCalled();
    voice.quiet(2);
    await Promise.resolve();
    expect(render.mock.calls.map(([s]) => s)).toEqual(["还需要确认一项。"]);
  });
});
