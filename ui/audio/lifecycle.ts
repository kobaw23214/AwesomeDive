
type SessionIntent = "exit" | "standby" | "wake" | "classify" | "discuss" | "mute" | "holdTask";

// Corrections often arrive after an unrelated desktop request. Match the
// entire command, never a verb found inside another instruction. A single
// "不是" is only a restart with an explicit imperative ("你直接…").
function directDeparture(zh: string) {
  const command = zh
    .replace(/^(?:嗯|呃|哦|好吧|好的|好啦|那就)+/u, "")
    .replace(/^(?:(?:不是){2,4}|不对|不對|不是(?=(?:你|您)?(?:直接|现在就|現在就|马上|馬上)))/u, "")
    .replace(/^(?:你|您|请|請|麻烦|麻煩|帮我|幫我|给我|給我|那就|就|直接|先|现在|現在|马上|馬上)+/u, "")
    .replace(/(?:[吧呀啊啦哦了嘛]|谢谢你?|謝謝你?|再见|再見)+$/u, "");
  // Accept this short ASR homophone only as the exact object of 退出.
  // In particular, neither 退出任务 nor 关闭吧 means end the conversation.
  if (/^退出(?:一下)?(?:(?:代务|代務)(?:模式)?|去|来|來)?$/u.test(command)) return true;
  return /^(?:退出|结束|結束|关闭|關閉|关掉|關掉)(?:一下)?(?:这次|這次|当前|當前|本次)?(?:语音对话|語音對話|对话|對話|聊天|会话|會話|语音模式|語音模式|(?:dive|dve|戴夫|戴维|戴維)(?:模式)?)$/u.test(command);
}

// Only a complete, direct utterance controls the voice session. In particular
// the ASR sometimes transcribes "Dive" as "dve". Never search for that token
// inside an instruction to type, close a window, or change a desktop target.
export function sessionIntent(raw: string, inTask: boolean): SessionIntent | undefined {
  const text = raw.normalize("NFKC").toLowerCase().trim().replace(/[。!！.、,;；\s]+$/u, "");
  if (!text || text.length > 160) return;
  const zh = text.replace(/\s+/g, "").replace(/[，,。!！、]/g, "");
  const en = text.replace(/\s+/g, " ").replace(/^(?:ok(?:ay)?[, ]+|please )+/i, "");
  const topic = /对话|對話|聊天|聊到|结束语音|語音模式|语音模式|dive|dve|戴夫|\b(?:conversation|our chat|voice mode)\b/i.test(text);
  const protectedText = /[“”‘’「」『』"《》`]|(?:如果|假如|假设|要是|比如|举例|示例|我说|他说|她说|你说的|意思|翻译|解释|为什么|怎么|如何|不要结束|不想结束|不要暂停|别结束|别退出|别暂停)|\b(?:if|example|means?|say|said|translate|explain|don.t|never|not)\b/.test(text);
  if (protectedText) return topic && !/^(?:输入|填写|搜索|打开|点击|改成|改为|type |write |open |search )/.test(text) ? "discuss" : undefined;
  const polite = /^(?:能不能|能否|可以|请你|麻烦你)(?:帮我|先)?(?:暂停|结束|关闭|退出)(?:一下)?(?:这次|本次|当前)?(?:对话|聊天|语音模式|dive模式)(?:吗|么)?\??$/.test(zh);
  if (!polite && /\?|吗$|嗎$|么$|呢$|是否|要不要|可不可以|能不能|会不会/.test(text)) return;
  if (directDeparture(zh)) return "exit";
  const body = zh.replace(/^(?:(?:嗯|好[的啦吧了]?|行了?|谢谢你?|辛苦了|那(?:就)?|我们|咱们|我們|今天|现在|这次|请你?|麻烦你?|帮我|可以|能否|能不能|你先|先|就|我想))+/u, "")
    .replace(/(?:[吧呀啊啦哦了嘛吗么]|\?|谢谢你?|再见)+$/u, "");
  const subject = /(?:(?:这次|本次|当前|當前|当天|當天|今天|现在|这场|这段|这个|我们)的?)?(?:语音对话|语音聊天|对话|對話|聊天|会话|通话|语音模式|语音|語音|(?:dive|dve|戴夫|戴维)(?:模式)?|(?:dave|div|戴芙|戴弗)模式)/;
  const parts = body.split(subject);
  // Allow both "verb + conversation" and "conversation + verb", with no
  // extra objects. A dialog box, file or quoted example is not this session.
  const verb = parts.length === 2 && !parts[1] ? parts[0]
    : parts.length === 2 && /^(?:把|将)?$/.test(parts[0]) ? parts[1] : "";
  if (/^(?:关闭麦克风|关麦|麦克风静音|别听了|不要再听了|停止收音)$/.test(zh.replace(/^(?:请|先|你先)/, "")) || /^(?:mute (?:the )?(?:microphone|mic)|stop listening)$/.test(en)) return "mute";
  // A standalone sign-off is a local command even after several side
  // questions. Never close Dive just because the model said goodbye.
  if (/^(?:退出|退出去|退出来)(?:一下)?$/.test(body) || /^(?:exit|quit)(?: please)?$/.test(en)) return "exit";
  if (/^(?:谢谢你?|好[的啦了]?|嗯|那)*(?:再见|再見|拜拜)$/.test(zh) || /^(?:拜拜|再见|再見|不聊了|不聊啦|不用聊了)(?:[，,。!！\s]*(?:谢谢|再见|拜拜))?$/.test(text) ||
      /^(?:聊|说|讨论|谈)?到这(?:儿|里)?(?:为止)?$|^(?:不聊|不谈|别聊)了?$/.test(body) ||
      /^(?:结束|結束|关闭|關閉|退出|终止|停止|挂断|断开|到此结束|关掉)(?:一下)?$/.test(verb) ||
      /^(?:bye(?: bye)?|goodbye|that['’]s all for (?:now|today)|let['’]s call it a day|(?:end|exit|close|leave|stop) (?:this |the |our )?(?:conversation|chat|dive(?: mode)?|voice mode))$/.test(en)) return "exit";
  if (/^(?:暂停|暫停|停|中断|挂起)(?:一下|一会儿?|下)?$/.test(verb) ||
      /^(?:稍后再聊|等会儿?再聊|暂停一下聊天|等我回来|稍等一下|待会儿?再说|等一下再聊|先休息一会儿?|一会儿?再聊|待会儿?再聊|等我回来再聊|休息一下|休息一会儿?|歇一会儿?|暂停一会儿?|稍微停一下|过一会儿?再聊|我去接个电话|等我一下|等我一会儿?)$/.test(body) ||
      /^(?:(?:pause|hold) (?:this |our |the )?(?:conversation|chat|dive(?: mode)?|voice mode)|let['’]s take a break|give me a minute)$/.test(en)) return "standby";
  if (/^(?:继续|繼續|恢复|恢復|重启|唤醒)(?:一下)?$/.test(verb) ||
      /^(?:接着聊|接着说|继续聊|继续说下去|接着聊天|回来继续聊|我回来|我回來|可以继续聊)$/.test(body) ||
      /^(?:(?:resume|continue) (?:this |our |the )?(?:conversation|chat|dive(?: mode)?|voice mode)|i['’]m back|let['’]s keep talking)$/.test(en)) return "wake";
  if (/^(?:暂停|暫停|等一等|稍等|等|停|停下|停一停)(?:一下|一会儿?|下|一阵子)?$/.test(body) ||
      /^(?:pause|hold on|wait)(?: a moment)?$/.test(en)) return inTask ? "holdTask" : "standby";
  if (!inTask) {
    if (/^停止$/.test(body)) return "standby";
    if (/^(?:结束|結束|到此为止)$/.test(body) || /^(?:end|exit)$/.test(en)) return "exit";
  }
  // Keep indirect leave-taking off the desktop path, including on timeout.
  // Ordinary questions, dictation, corrections and action requests skip the model.
  if (!/^(?:打开|关闭窗口|输入|按|点击|写|搜索|编辑|复制|把.+改|改成|改为|查看|切换|open |type |click |write |search |change )/.test(body) &&
      (/^(?:结束|退出|暂停|关闭|停止).{0,10}(?:语音)?(?:对话|聊天|会话|通话|dive模式)$/.test(body) ||
      /(?:聊|谈|说|对话|这次交流|通话|dive).*(?:够了|下次|改天|到此|到这里|先停|结束|算了|歇|差不多)|(?:稍后|待会|等下|改天|明天|回头|下次|过会|晚点|先不|不用再).*(?:再说|再聊|接着|继续聊|谈|聊了)|(?:我要|我去|我得|我先|让我).*(?:离开|开会|电话|走了|出门|忙一会|休息|下线)|(?:歇会|告辞|先这样|先到这里|下次见|先缓缓)/.test(body) ||
      /\b(?:talk later|got to go|wrap (?:it|this) up|take a break|back in a minute)\b/.test(en))) return "classify";
  if (topic && /^(?:别|不要|不想|不需要|请不要|并非|不是|无需)/.test(body)) return "discuss";
}

