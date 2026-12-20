import { call, receivePacket, retireVoice } from "./audio/native";
import { holdInput, replyMode, localCommand, renderAnswer } from "./audio/content";
import { createVoice } from "./audio/voice";

const doc = document.documentElement;
// Start the read in parallel with the Wasm download. Keep the boot screen
// language-neutral until the host has loaded the saved preferences.
const languageReady = call("GetLanguage").catch(() => null).then(value => {
  doc.lang = value === "en" ? "en" : "zh-CN";
  const loading = document.querySelector("#boot span");
  if (loading) loading.textContent = doc.lang === "en" ? "Opening AwesomeDive…" : "正在打开 AwesomeDive…";
});
const system = matchMedia("(prefers-color-scheme: dark)");
function theme(name?: string) {
  if (name) {
    doc.dataset.theme = name;
    try { localStorage.setItem("pogo.connect.theme", name); } catch {}
  }
  const dark = doc.dataset.theme === "dark" || doc.dataset.theme === "system" && system.matches;
  void call("Appearance", dark).catch(() => {});
}
try { doc.dataset.theme = localStorage.getItem("pogo.connect.theme") || "system"; } catch { doc.dataset.theme = "system"; }
system.addEventListener("change", () => theme());

let send: (kind: string, text: string) => void;
let speechEpoch = 0;
const voice = createVoice((kind, text) => send(kind, text));
// Opening a review, dictation or pending strip can reduce the space
// for messages without any new chat line. Follow the latest message only
// when the user has not scrolled away.
const followLatest = new ResizeObserver(entries => {
  for (const {target} of entries) {
    if (target.isConnected && target.getAttribute("data-follow") === "true")
      target.scrollTop = target.scrollHeight;
  }
});
let observed: HTMLElement | undefined;
const host = {
  async invoke(method: string, json: string) {
    const res = await call(method, ...JSON.parse(json));
    return JSON.stringify(res ?? null);
  },
  async events(callback: typeof send) {
    send = (kind, text) => {
      const epoch = speechEpoch;
      queueMicrotask(() => {
        if (epoch !== speechEpoch && ["speech-start", "partial", "submit", "speech-long"].includes(kind)) return;
        callback(kind, text);
      });
    };
    if (!window.__TAURI__) throw new Error("host missing");
    await window.__TAURI__.event.listen("local:dive", e => send("dive", JSON.stringify(e.payload)));
    await window.__TAURI__.event.listen("local:badge", e => send("badge", String(e.payload)));
    await window.__TAURI__.event.listen("local:download", e => send("download", String(e.payload)));
    await window.__TAURI__.event.listen("local:speech", ({ payload }) => {
      if (payload?.warm) send("warm", payload.warm);
      else receivePacket(payload);
    });
    document.getElementById("boot")?.remove();
    theme();
    void call("Ready").catch(() => {});
    document.addEventListener("visibilitychange", () => { if (!document.hidden) send("visible", ""); });
    setInterval(() => send("poll", ""), 1750);
  },
  theme, markdown: renderAnswer,
  holdInput, replyMode,
  command: (input: string, active: boolean) => localCommand(input, active) ?? "",
  action(action: string, text: string) {
    if (action === "discard" || action === "mute" || action === "close") {
      speechEpoch++;
      retireVoice();
    }
    switch (action) {
      case "preset": voice.configure(JSON.parse(text)); break;
      case "demo": voice.demo(); break;
      case "discard": voice.discardUtterance(); break;
      case "read-on": { const {turn, index, body} = JSON.parse(text); voice.readOn(turn, index, body); break; }
      case "expect": voice.expect(Number(text)); break;
      case "silence": voice.silence(); break;
      case "step": { const {turn, body} = JSON.parse(text); voice.step(turn, body); break; }
      case "cancel-step": voice.cancelStep(text ? Number(text) : undefined); break;
      case "quiet": voice.quiet(Number(text)); break;
      case "say": { const {turn, body, final} = JSON.parse(text); voice.say(turn, body, final); break; }
      case "mic": void voice.listen(false); break;
      case "check": void voice.listen(true); break;
      case "failed": voice.failed(); break;
      case "close": followLatest.disconnect(); observed = undefined; voice.close(); break;
      case "mute": voice.mute(); break;
      case "results": requestAnimationFrame(() => {
        document.querySelector(".audio .stats")?.scrollIntoView({block: "nearest"});
      }); break;
      case "scroll": requestAnimationFrame(() => {
        const box = document.getElementById("messages");
        if (box && observed !== box) {
          followLatest.disconnect();
          followLatest.observe(box);
          observed = box;
        }
        if (box) box.scrollTop = box.scrollHeight;
      }); break;
    }
  },
};
window.addEventListener("pagehide", () => {
  voice.close();
  void call("LocalStop").catch(() => {});
});
Object.assign(window, { diveHost: host });
const modulePath = "/generated/interface.js";
Promise.all([import(/* @vite-ignore */ modulePath), languageReady]).then(([m]) => m.default()).catch(() => {
  const boot = document.getElementById("boot");
  if (boot) boot.textContent = doc.lang === "en" ? "Could not load the interface. Restart AwesomeDive." : "无法打开应用界面，请重新启动 AwesomeDive。";
});
