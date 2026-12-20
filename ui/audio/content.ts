import MarkdownIt from "markdown-it";
import { sessionIntent } from "./lifecycle";
import { diveIntent } from "./intent";

// Never turn a model response into an external request, URL action or
// executable markup. Display formatted link text and image alternatives.
const md = new MarkdownIt({ html: false, breaks: true, linkify: false });
md.renderer.rules.link_open = md.renderer.rules.link_close = () => "";
md.renderer.rules.image = (tokens, index) => md.utils.escapeHtml(tokens[index].content);
export const renderAnswer = (text: string) => md.render(text);

export function localCommand(text: string, inTask = true) {
  const session = sessionIntent(text, inTask);
  if (session === "discuss" || session === "classify") return;
  if (session === "holdTask") return "pause";
  if (session) return session;
  const words = text.normalize("NFKC").trim().replace(/[。.！!\s]+$/u, "");
  if (/[?？]$/u.test(words)) return;
  if (/^(?:please )?clear (?:marks|annotations)$/i.test(words)) return "clear-marks";
  if (/^(?:please )?resume reading$/i.test(words)) return "read-on";
  if (/^(?:please )?stop (?:model )?requests$/i.test(words)) return "halt";
  if (/^(?:let me take over|i(?:['’]ll| will) take over)$/i.test(words)) return "takeover";
  if (/^(?:please )?stop (?:speaking|reading aloud|playback)$/i.test(words)) return "quiet";
  if (/^(?:please )?start dictation$/i.test(words)) return "dictate";
  if (/^(?:please )?(?:stop|end) dictation$/i.test(words)) return "dictate-end";
  const phrase = words.replace(/^(?:不是){1,2}[, ]*(?=你直接退出)/u, "")
    .replace(/^(?:嗯|啊|哎|呃|麻烦你?|请你?|你直接|直接|我们|咱们|那就|先|今天|好吧|好的|好)[, ]*/u, "")
    .replace(/[吧啊呀了]+$/u, "").replace(/\s/g, "");
  if (/^(?:清除|清空|擦掉|去掉)(?:屏幕上?的?|所有|全部)?(?:圈选|标注|标记|指示箭头)$/u.test(phrase)) return "clear-marks";
  if (/^(?:(?:开始|开启|进入)听写(?:模式)?|(?:把)?下面(?:一|两|这)?句(?:话)?照录|(?:把)?下面(?:这|一|下一)?句话记到草稿里)$/u.test(phrase)) return "dictate";
  if (/^(?:结束|停止)听写(?:并停止|和)(?:当前)?任务$/u.test(phrase)) return "stop-dictation";
  if (/^(?:(?:结束|停止|退出)听写(?:模式)?|听写结束)$/u.test(phrase)) return "dictate-end";
  if (/^(?:恢复|继续|接着)(?:刚才的?)?(?:朗读|播报|往下读|读)$|^从刚(?:才|刚)那(?:里|儿)(?:往下|接着)读$/u.test(phrase) &&
      !/(?:下面|这段|文档|第|[“”"'?]|换|把)/u.test(phrase)) return "read-on";
  if (/^(?:由我接手|(?:现在|这一步|这步)?我来(?:接手|操作|处理)?|暂时别动)$/u.test(phrase)) return "takeover";
  if (/^(?:本次|本场|这次|整个|接下来|以后|从现在起|从现在开始|从这一刻起)?(?:对话|会话)?,?(?:都)?(?:只用文字|仅用文字|仅显示文字|只显示文字|不要再念|别再念|关闭播报|不要朗读|不再朗读|不再播报)(?:回复|回答|继续)?$/u.test(phrase) ||
      /^(?:please )?(?:text only|only show text|do not read aloud)(?: from now on)?$/i.test(words)) return "text-all";
  if (/^(?:这一条|本条|这条|下条|下一条|下一句)(?:回复)?(?:只用文字|只显示文字|不要播报|不要朗读|别念|不念|不要念)$/u.test(phrase)) return "text-next";
  if (/^(?:这一步|本次|整个会话)?(?:只接受|仅接受|只允许|仅)(?:我|我在)?(?:用)?键盘(?:上|输入)?的?确认$/u.test(phrase)) return "keyboard";
  if (/^(?:不要|不想|别|停止)再?(?:产生|使用|消耗|花)(?:额外|更多)?(?:费用|额度|钱|积分)(?:,?(?:先)?停(?:下|下来|止|止任务)?)?$/u.test(phrase)) return "halt";
  if (/^(?:退出|退出去|(?:结束|退出)(?:当前|当天|今天|本次)?(?:的)?(?:语音|对话|聊天|会话)|关闭(?:对话|聊天)|不聊了?|再见|拜拜|(?:结束|退出|关闭)(?:本机|本地)?(?:Dive|戴夫|代务)(?:模式)?)$/iu.test(phrase) ||
      /^(?:exit|quit|stop (?:the )?conversation|goodbye|bye|end (?:this )?chat)$/i.test(words)) return "exit";
  if (/^(?:暂停|停止|打断|结束)(?:播报|朗读|说话)$|^(?:别说|别念|别读|不要念|打住)$/u.test(phrase)) return "quiet";
  if (/^(?:暂停|停一下)(?:对话|聊天|会话|语音)$/u.test(phrase)) return "standby";
  if (/^(?:继续|恢复)(?:对话|聊天|会话|语音)$/u.test(phrase)) return "wake";
  // Compound corrections and negations with a new target belong to the
  // context-aware controller, not the single-command shortcut.
  if (/[，,。；;]/u.test(words)) return;
  // diveIntent can prefix-match a tentative pause. On a full transcript,
  // keep any remaining request for the contextual router.
  if (/^(?:别|別|不要|不用|不必|不许|不准|不能|不再)/u.test(phrase) &&
      !/^(?:别|別|不要|不许|不准|不能|不再)(?:再)?(?:点|點|动|動|继续|繼續|操作|执行|執行)(?:任务|这个任务|鼠标)?$/u.test(phrase)) return;
  const { kind } = diveIntent(phrase);
  if (kind === "exit" || kind === "pause" || kind === "resume" || kind === "stop") return kind;
}

// Local vetoes only. Do not treat these as positive permission to act.
// Quoted examples and questions still reach the model with their full text.
export function holdInput(raw: string) {
  // Only hold input. These commands can never resume a task or approve a click.
  const en = raw.normalize("NFKC").trim().replace(/\s+/g, " ");
  if (/^(?:please )?(?:(?:do not|don['’]t) (?:click|type|send|submit|continue|move|open|close|delete)|let me take over|i(?:['’]ll| will) take over)[.!]?$/i.test(en)) return true;
  const words = raw.normalize("NFKC").replace(/\s/g, "");
  if (/[“”"'「」『』?？]|(?:是|叫|指的?是)(?:按钮|控件|窗口|选项|名字|什么)|(?:意思|怎么|为什么)/u.test(words)) return false;
  return /^(?:(?:不对|不是|不|停一下|等一下|等下),)?(?:请你?|你)?(?:先)?(?:别|不要|停止|暂停|不许)(?:再)?(?:点|动|执行|操作|输入|填|写|改|发送|打开|提交|关|删|继续|翻|按|切换)/u.test(words)
    || /^(?:请)?(?:这一步|这步)?我(?:自己)?来(?:操作|处理|选|接手|填|输)/u.test(words)
    || /^(?:先停一下|等一下|不对|暂停操作|先暂停|暂停任务|你先别动)[,。!]/u.test(words);
}

export function replyMode(raw: string): "" | "once" | "session" {
  const body = raw.normalize("NFKC").replace(/\s/g, "");
  // A negative output directive is enforced before the first delta. A
  // false positive can suppress speech, never silently enable a provider.
  if (/(?:这次|本次|这场|整场|整个|这段时间|接下来|以后|从现在起|从现在开始|从这一刻起)(?:对话|会话)?,?(?:都)?(?:只用文字|用文字回复|仅用文字|仅显示文字|只显示文字|不要(?:再)?(?:念|读|朗读|播报|合成)|不再(?:念|读|朗读|播报|合成)|别(?:再)?(?:念|读|朗读|播报|合成))/u.test(body)) return "session";
  return /(?:只用文字|只发文字|仅用文字|仅显示文字|只显示文字|仅文字|静音回答|不出声|(?:不要|别|不用|不许|不准|不)(?:再)?(?:念|读出|朗读|播报|合成语音|发出声音))|textonly|donotreadaloud/iu.test(body) ? "once" : "";
}
