import { describe, expect, it } from "vitest";
import { localCommand, renderAnswer } from "./content";

describe("local session commands", () => {
  it.each([
    ["退出 Dive。", "exit"], ["不是不是，你直接退出吧。", "exit"], ["结束当天对话吧。", "exit"],
    ["暂停对话", "standby"], ["继续对话", "wake"], ["停止播报", "quiet"], ["先别说了", "quiet"],
    ["暂停任务", "pause"], ["继续吧", "resume"], ["停止任务", "stop"], ["请先停一下", "pause"],
  ])("handles %s locally", (text, control) => expect(localCommand(text)).toBe(control));

  it.each([
    "关闭这个软件。", "能把那个软件给关了吗？", "退出当前窗口", "继续？", "他刚才说了“退出”",
    "不要退出", "不要再关闭，改成最小化。", "停止播报是什么意思", "不要再继续这个任务，改成看屏幕",
  ])("leaves %s to contextual interpretation", text => expect(localCommand(text)).toBeUndefined());
});

describe("local desktop assistant markdown", () => {
  it("preserves formatting but never requests embedded images, navigates, or renders raw html", () => {
    const html = renderAnswer("**完成**\n\n- [网站](https://example.org)\n- ![<img>](https://example.org/a.png)\n\n<script>alert(1)</script>");
    expect(html).toContain("<strong>完成</strong>");
    expect(html).toContain("<li>网站</li>");
    expect(html).toContain("&lt;img&gt;");
    expect(html).not.toMatch(/<script|<img|href|src|example\.org/);
  });
});

import { holdInput, replyMode } from "./content";

describe("only complete commands are consumed locally", () => {
  it.each(["先别点只说位置", "先别点，只说位置。", "不要点，只告诉我在哪", "这一步我来选"])("retains %s after inhibiting input", text => {
    expect(holdInput(text)).toBe(true);
    expect(localCommand(text)).toBeUndefined();
  });
  it.each(["先别点是按钮名字", "“不要点”这个词是什么意思？", "不用停，继续点", "不要点是什么意思", "下一步在哪"])("does not pause on %s", text => {
    expect(holdInput(text)).toBe(false);
    expect(localCommand(text)).toBeUndefined();
  });
  it.each([["别念了","quiet"],["这一条不要念","text-next"],["这次会话只用文字","text-all"],
    ["只显示文字","text-all"], ["从这一刻起，只显示文字。","text-all"], ["仅显示文字","text-all"], ["text only","text-all"],
    ["只接受键盘确认","keyboard"], ["仅键盘确认","keyboard"], ["先停止听写","dictate-end"],["继续朗读","read-on"],
    ["这一步我来","takeover"],["不要再产生费用，先停下来","halt"],["清除标注","clear-marks"]])("recognizes %s", (text,command) => {
      expect(localCommand(text)).toBe(command);
  });
  it("chooses the speech policy before the first model delta", () => {
    expect(replyMode("帮我找一下地点，这条只显示文字")).toBe("once");
    expect(replyMode("别念出来，帮我读这段")).toBe("once");
    expect(replyMode("请你整个会话都不要播报，告诉我时间")).toBe("session");
    expect(replyMode("现在几点了？")).toBe("");
  });
});

describe("English controls", () => {
  it.each([
    ["End conversation.", "exit"], ["Pause conversation", "standby"],
    ["Resume the conversation", "wake"], ["Stop speaking!", "quiet"],
    ["Start dictation", "dictate"], ["Stop dictation", "dictate-end"],
    ["Resume conversation?", undefined], ["Do not end conversation", undefined],
    ["Explain how to pause conversation", undefined],
  ])("%s", (text, expected) => expect(localCommand(text!)).toBe(expected));
});

it("recognizes English local controls without turning questions into commands", () => {
  expect(localCommand("Clear marks")).toBe("clear-marks");
  expect(localCommand("Stop requests")).toBe("halt");
  expect(localCommand("Resume reading.")).toBe("read-on");
  expect(localCommand("I'll take over")).toBe("takeover");
  expect(holdInput("Please don’t click.")).toBe(true);
  expect(holdInput("I'll take over!")).toBe(true);
  expect(holdInput("What does 'don't click' mean?")).toBe(false);
  expect(localCommand("Explain how to stop requests")).toBeUndefined();
});
