import { describe, expect, it, vi } from "vitest";
import { echoGate } from "./echo";
import { NearSpeech } from "./nearSpeech";

function controller(spoken: string) {
  const refs = [spoken];
  const paused = vi.fn();
  const ctx = { task: () => 1, references: () => refs.slice() };
  const gate = echoGate(ctx, paused);
  gate.begin(1);
  return { refs, paused, ctx, gate };
}

describe("local speaker rejection", () => {
  it.each([
    ["收到，我开始操作了。", "收缴。", "收到我开始操作了。"],
    ["好，先停在这里。", "好。", "好先庭在这里"],
    ["Say continue to proceed.", "continue", "continue"],
    ["你可以说继续", "继续", "继续"],
  ])("doesn't publish, pause or resume on speaker leakage from %s", (source, preview, final) => {
    const { gate, paused } = controller(source);
    expect(gate.text(preview, 1, false)).toBeUndefined();
    expect(gate.text(final, 1, true)).toBeUndefined();
    gate.near(1);
    expect(paused).not.toHaveBeenCalled();
  });
  it("leaves the normal path immediate, including requests while TTS is disabled", () => {
    const accept = vi.fn();
    const g = echoGate({ references: () => [], task: () => 3 }, accept);
    g.begin(1);
    expect(accept).toHaveBeenCalledExactlyOnceWith(1);
    expect(g.text("继续", 1, true)).toBe("继续");
  });
  it("retains the spoken reference across a change of sentence and the end of TTS", () => {
    const { refs, gate, paused } = controller("Here is an example.");
    refs.push("Open a new window.");
    expect(gate.text("Open a new window", 1, false)).toBeUndefined();
    refs.length = 0;
    expect(gate.text("Open a new window", 1, true)).toBeUndefined();
    expect(paused).not.toHaveBeenCalled();
  });
  it("separates the user's command from a greeting only after independent near speech", () => {
    const { gate, paused } = controller("明白，已更新任务。");
    gate.near(1); gate.near(1);
    expect(gate.text("明白，继续。", 1, true)).toBe("继续。");
    expect(paused).toHaveBeenCalledOnce();
    const other = controller("不能继续。");
    other.gate.near(1);
    expect(other.gate.text("不能继续。", 1, true)).not.toBe("继续。");
  });
  it("ignores old evidence across a task boundary, mute and new utterance", () => {
    const { gate, paused, ctx } = controller("好的。");
    ctx.task = () => 2;
    gate.near(1); expect(gate.text("继续", 1, true)).toBeUndefined();
    gate.begin(2); gate.reset();
    gate.near(2); gate.begin(3); gate.near(2);
    expect(paused).not.toHaveBeenCalled();
    expect(gate.text("暂停", 3, false)).toBe("暂停");
    expect(paused).toHaveBeenCalledExactlyOnceWith(3);
  });
  it("requires persistent near speech above the calibrated level during playback", () => {
    const detector = new NearSpeech();
    const frame = (level: number) => new Float32Array(512).fill(level);
    detector.push(frame(0.12), 1, 1);
    for (let i = 0; i < 11; i++) detector.push(frame(0.12), 1);
    detector.push(frame(0), 0, undefined, true);
    detector.playback(true);
    detector.push(frame(0.025), 1, 2);
    for (let i = 0; i < 18; i++) expect(detector.push(frame(0.04), 1)).toBeUndefined();
    expect(detector.push(frame(0.13), 1)).toBeUndefined();
    expect(detector.push(frame(0.11), 1)).toBe(2);
    expect(detector.push(frame(0.16), 1)).toBeUndefined();
    detector.reset();
    detector.push(frame(0.025), 1, 3);
    for (let i = 0; i < 18; i++) expect(detector.push(frame(0.13), 1)).toBeUndefined();
  });
});

it("never pauses on uncertain intermediate ASR when aligned to local playback", () => {
  const { gate, paused } = controller("I'm reading the text now. 输入框里已输入一些文字。");
  expect(gate.text("输入矿里已输入来。", 1, false)).toBeUndefined();
  expect(gate.text("输入框里已输入一些文字。", 1, true)).toBeUndefined();
  expect(paused).not.toHaveBeenCalled();
});

it("requires a near speech preview before excluding a matching spoken prefix from a request", () => {
  const a = controller("测试程序已准备好了。");
  a.gate.near(1);
  expect(a.gate.text("测试请帮忙看桌面", 1, true)).toBe("测试请帮忙看桌面");
  const b = controller("测试程序已准备好了。");
  b.gate.near(1);
  b.gate.text("请帮忙看桌", 1, false);
  expect(b.gate.text("测试请帮忙看桌面", 1, true)).toBe("请帮忙看桌面");
  const c = controller("不要再点击。");
  c.gate.near(1);
  c.gate.text("打开第二页", 1, false);
  expect(c.gate.text("不要打开第二页", 1, true)).toBe("不要打开第二页");
});

it("allows an emergency pause even without calibration, never a derived resume", () => {
  const a = controller("收到，我开始了。");
  expect(a.gate.text("收到暂停。", 1, true)).toBe("暂停。");
  const b = controller("收到，我开始了。");
  expect(b.gate.text("收到继续。", 1, true)).not.toBe("继续。");
});

it.each([
  ["明白，已更新任务。", "明白继续更新任务。"],
  ["正在查看第二个窗口的资料。", "请帮我取消查看第二个窗口的资料。"],
  ["I can make a presentation.", "please stop make a presentation."],
])("drops commands contaminated by uncancelled playback from %s", (source, contaminated) => {
  const { gate, paused } = controller(source);
  gate.near(1);
  expect(gate.text(contaminated, 1, true)).toBe("");
  expect(paused).toHaveBeenCalledOnce();
});
