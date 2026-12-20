import { describe, it, expect } from "vitest";
import { sessionIntent } from "./lifecycle";

describe("conversation controls", () => {
  it.each(["今天就聊到这儿吧。", "我们今天先聊到这里吧", "好了，谢谢，再见", "结束对话", "请帮我把对话关掉", "退出dve模式。",
    "麻烦你关闭语音对话", "结束这次对话", "可以结束对话吗？", "不聊了", "Bye!", "End the conversation"])("exits on %s", s => {
    expect(sessionIntent(s, true)).toBe("exit");
  });
  it.each(["我们先暂停一下对话吧。", "请暂停 Dive 模式", "我去接个电话", "等我一下", "暂停对话",
    "把对话暂停一下", "我们先休息一下", "Pause the conversation", "Give me a minute"])("rests on %s", s => {
    expect(sessionIntent(s, true)).toBe("standby");
  });
  it.each(["继续对话", "我们接着聊吧。", "恢复对话。", "我回来了", "resume conversation"])("wakes on %s", s => {
    expect(sessionIntent(s, true)).toBe("wake");
  });
  it.each(["先别动", "暂停", "结束任务", "停止播报", "继续任务", "打开聊天窗口", "关闭对话框",
    "如果说结束对话会怎样", "你怎么知道我要退出 Dive", "不要结束对话", "暂停对话是什么意思",
    "输入“今天就聊到这儿吧”", "请在文档中输入结束对话", "改成点击结束对话按钮", "按下退出键",
    "帮我写一段结束对话的文字", "暂停对话？", "Should I end our conversation?", "Don't end the conversation"])("doesn't change session on %s", s => {
    expect(["exit", "wake", "standby", "classify"]).not.toContain(sessionIntent(s, true));
  });
  it("uses local controls before sending an indirect cue for classification", () => {
    expect(sessionIntent("先暂停一下", false)).toBe("standby");
    expect(sessionIntent("我们先暂停一下吧", true)).toBe("holdTask");
    expect(sessionIntent("结束吧", false)).toBe("exit");
    expect(sessionIntent("我得出门了，咱们回头再聊", true)).toBe("classify");
    expect(sessionIntent("关闭麦克风", true)).toBe("mute");
  });
});

it.each(["不要退出吧", "退出浏览器吧", "退出全屏", "退出吧是什么意思？", "输入“退出吧”", "如何结束当天对话", "结束当前任务"])(
  "does not close Dive on %s", phrase => {
    expect(sessionIntent(phrase, false)).not.toBe("exit");
  });

describe("direct sign-offs after a correction", () => {
  it.each(["不是不是，你直接退出吧。", "不是你直接退出代务吧。", "不是，不是，你直接退出 Dive 模式吧。",
    "呃，那就直接退出吧", "不是不是，直接退出。", "请你直接退出 Dive", "不对，您直接结束这次对话吧。", "你直接退出代务模式吧！"])(
    "locally ends the session for %s", phrase => {
      for (const active of [true, false]) expect(sessionIntent(phrase, active)).toBe("exit");
    });
  it.each(["关闭两个窗口", "关闭吧", "你直接关闭吧", "不是不是，你直接关闭吧", "不是，你直接退出这个软件吧。",
    "退出聊天窗口", "关闭对话框", "你直接退出全屏吧", "退出任务", "你直接退出代务软件吧", "退出当前账号",
    "不是退出吧", "不是你退出", "别直接退出", "请你不要直接退出代务", "不是不是，你别退出吧",
    "不要退出 Dive", "退出吧是什么意思？", "如何退出代务？", "你直接退出吧？", "输入你直接退出吧",
    "请搜索不是你直接退出代务吧", "“不是不是，你直接退出吧。”", "他说你直接退出吧", "假如你直接退出会怎样"])(
    "doesn't infer an exit from %s", phrase => {
      for (const active of [true, false]) expect(["exit", "classify"]).not.toContain(sessionIntent(phrase, active));
    });
});
