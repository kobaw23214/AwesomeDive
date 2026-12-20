import { describe, expect, it } from "vitest";
import { diveIntent } from "./intent";

describe("local voice commands", () => {
  it.each(["停。", "暂停！", "先别点", "暂停，等我说完。", "请暂停一下。", "暂停执行", "等一下", "不要继续", "請暫停", "Please pause."])("holds on %s", raw => {
    expect(diveIntent(raw).kind).toBe("pause");
  });
  it.each(["继续。", "請繼續！", "恢复执行", "resume", "Continue."])("requires an explicit resume: %s", raw => {
    expect(diveIntent(raw).kind).toBe("resume");
  });
  it.each(["继续？", "不要继续。", "继续？我再想想", "说出“继续”", "不能继续", "Don't resume.", "改为不要继续。", "暂停后继续"])("never resumes on %s", raw => {
    const x = diveIntent(raw);
    expect(x.kind).not.toBe("resume");
    if (x.kind === "edit") expect(x.resume).toBe(false);
  });
  it("preserves the goal while removing the explicit trailing command", () => {
    expect(diveIntent("改成搜索纪录片，然后继续。")).toEqual({ kind: "edit", text: "改成搜索纪录片", resume: true });
    expect(diveIntent("改为查找继续教育。")).toEqual({ kind: "edit", text: "改为查找继续教育", resume: false });
    expect(diveIntent("Change to red and continue")).toEqual({ kind: "edit", text: "Change to red", resume: true });
    expect(diveIntent("打开浏览器。")).toEqual({ kind: "start", text: "打开浏览器" });
    expect(diveIntent("改为。").kind).toBe("unclear");
    expect(diveIntent("停止任务。").kind).toBe("stop");
    expect(diveIntent("退出 Dive 模式").kind).toBe("exit");
  });
});
