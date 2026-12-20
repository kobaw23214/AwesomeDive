export type DiveIntent = { kind: "pause" | "stop" | "exit" | "resume" | "unclear" } |
  { kind: "edit"; text: string; resume: boolean } | { kind: "start"; text: string };

// Match the whole utterance. A negation, quote or embedded "continue" must
// never resume a paused task. Only an explicit edit can replace its goal.
export function diveIntent(raw: string): DiveIntent {
  const text = raw.trim().replace(/[。.!！?？,，、;；\s]+$/u, "").trim();
  const words = text.normalize("NFKC").replace(/^(?:请|請|麻烦你|please\s+)/i, "")
    .replace(/\s+/g, " ").trim();
  const command = words.replace(/\s+/g, "").toLowerCase();
  if (!command || !/[\p{L}\p{N}]/u.test(command)) return { kind: "unclear" };
  if (/^(?:退出|关闭|關閉)(?:dive|戴夫|语音|語音)(?:模式)?$|^(?:exit|leave)dive$/.test(command)) return { kind: "exit" };
  if (/^(?:停止|结束|結束|取消|終止|终止)(?:当前|當前|本次)?(?:任务|任務|操作|执行|執行|控制)?$|^(?:stop|cancel)(?:(?:the)?(?:current)?task)?$/.test(command)) return { kind: "stop" };
  if (/[?？]$/u.test(raw.trim()) && /^(?:继续|繼續|恢复|恢復|resume|continue)/.test(command)) return { kind: "unclear" };
  if (/^(?:继续|繼續|恢复|恢復)(?:吧|执行|執行|操作|任务|任務|运行|運行)?$|^(?:resume|continue)(?:(?:the)?(?:current)?task)?$/.test(command)) return { kind: "resume" };
  if (/^(?:别说了|別說了|打住|停止播报|停止播報|先别说|先別說|停|先停|暂停|暫停|等|等等|稍等|等一等|停一停|停下|先暂停|先暫停)(?:一下|下|来|來|吧|执行|執行|任务|任務|操作)?$|^(?:pause(?:(?:the)?(?:current)?task)?|wait|holdon|ting|停ing)$/.test(command) ||
      /^(?:先)?(?:别|別|不要|不用|不必|不许|不准|不再|不能)(?:再|点|點|动|動|继续|繼續|操作|执行|執行|恢复|恢復)|^(?:don['’]?t|do not|never)\s+(?:continue|resume)/i.test(words)) return { kind: "pause" };
  const edit = /^(?:(?:不对|不對|不是这个|不是這個|等一下|先暂停|暂停|停一下|actually\b)[,，、\s]*)?(?:(?:(?:把|将|將)[^,，。;；!?！？]+?)?(?:改口|改为|改為|改成|改一下|改下|换成|換成|改搜|重新改|改目标)|change (?:(?:it|the (?:task|goal|target)) )?to\b|instead\b)[,，、:：\s]*/i.exec(words);
  if (edit) {
    let body = words.slice(edit[0].length);
    const next = /(?:[,，。;；、]\s*(?:然后|然後)?\s*|然后|然後|\s+and\s+)(?:继续|繼續|resume|continue)(?:执行|執行|操作|吧)?$/i.exec(body);
    if (next) body = body.slice(0, next.index).trim();
    if (!body || !/[\p{L}\p{N}]/u.test(body)) return { kind: "unclear" };
    // Keep the verb and qualifiers for the desktop planner.
    return { kind: "edit", text: edit[0] + body, resume: !!next && !/(?:别|別|不|勿|不要|don't|never|not)\s*(?:再)?(?:继续|繼續|resume|continue)/i.test(body) };
  }
  if (/^(?:暂停|暫停|先停一下|等等)[,，。!！\s]*(?:等我说完|等我說完|等一下|稍等|先别动|先別動)$/.test(command)) return { kind: "pause" };
  if (command.length < 2 || /^(?:嗯+|啊+|呃+|好的?|好吧|谢谢|謝謝|ok(?:ay)?|thanks|再见|再見|拜拜|噢+|uh+|um+)$/i.test(command)) return { kind: "unclear" };
  return { kind: "start", text };
}
