import { diveIntent } from "./intent";

function normalize(text: string) {
  return text.normalize("NFKC").toLowerCase().replace(/[^\p{L}\p{N}]/gu, "");
}

// ASR can hear a fragment, not necessarily the beginning of a sentence.
// Count adjacent pairs so punctuation and a few homophones do not defeat
// matching, while retaining short, distinct commands.
export function isPlaybackEcho(transcript: string, spoken: string) {
  if (!spoken) return false;
  const words = normalize(transcript);
  const reference = normalize(spoken);
  if (!words || reference.includes(words)) return true;
  if (words.length < 4) return false;
  // One substituted syllable breaks two adjacent pairs in a short phrase.
  // Check a contiguous match to avoid lowering the threshold for unrelated text.
  if (words.length <= 12) {
    for (let i = 0; i + words.length <= reference.length; i++) {
      let mismatch = 0;
      for (let j = 0; j < words.length; j++) {
        if (words[j] !== reference[i + j] && ++mismatch > 1) break;
      }
      if (mismatch <= 1) return true;
    }
  }
  let matched = 0;
  for (let i = 1; i < words.length; i++) {
    if (reference.includes(words.slice(i - 1, i + 1))) matched++;
  }
  return matched >= Math.max(words.length - 3, (words.length - 1) * 0.64);
}

// Speaker leakage may precede a command within ONE continuous VAD segment.
// Only a literal prefix of a spoken chunk can be removed. Never turn a
// question, negation or a quoted command into permission to resume.
function removeGreeting(raw: string, references: string[], near: boolean, previews: string[]) {
  let prefix = "";
  for (const chunk of references) {
    const source = normalize(chunk);
    let count = 0;
    for (const char of raw) {
      count += char.length;
      const head = raw.slice(0, count);
      const key = normalize(head);
      if (key && !source.startsWith(key)) break;
      if (!key || head.length <= prefix.length || /[不別别没沒勿无無否?？"'“‘]|\b(?:no|not|never|don)\b/i.test(head)) continue;
      const rest = raw.slice(count).replace(/^[\s,，。!！、]+/u, "");
      if (!rest || isPlaybackEcho(rest, chunk)) continue;
      const intent = diveIntent(rest);
      // For ordinary requests require a matching independent near-field
      // preview. Never strip arbitrary text to manufacture a command.
      if (!near && intent.kind !== "pause") continue;
      const suffix = normalize(rest);
      const supported = intent.kind === "start" && key.length <= 4 &&
        previews.some(s => s.length >= 4 && suffix.startsWith(s));
      if (supported || intent.kind === "pause" || intent.kind === "stop" ||
          (intent.kind === "edit" && !intent.resume) ||
          (intent.kind === "resume" && key.length >= 2 && !references.some(s => normalize(s).includes(normalize(rest))))) {
        prefix = head;
      }
    }
  }
  return raw.slice(prefix.length).replace(/^[\s,，。!！、]+/u, "");
}

// If a second source keeps speaking after local cancellation, the ASR
// may glue its tail to a real utterance. Never truncate such a composite
// transcript into an executable request (especially a derived resume).
function containsSpeakerTail(text: string, refs: string[]) {
  const words = normalize(text);
  if (words.length <= 4) return false;
  return refs.some(source => {
    const ref = normalize(source);
    if (ref.length < 4) return false;
    // A short, common ending alone is inconclusive. Require at least four
    // Han characters or eight letters, and a substantial part of the chunk.
    const min = Math.max(Math.ceil(ref.length * 0.4), /[\p{Script=Han}]/u.test(ref) ? 4 : 8);
    return ref.length >= min && words.endsWith(ref.slice(-min));
  });
}

export type EchoContext = { references: () => string[]; task: () => number };
type Reading = { previews: string[]; id: number; task: number; refs: string[]; accepted: boolean; near: boolean };

// A candidate neither changes the UI nor pauses the task. Only independent
// near speech, a distinctive preview or a non-echo final can promote it.
// A preview may request a pause but can never send, steer or resume.
export function echoGate(context: EchoContext, accept: (id: number) => void) {
  let current: Reading | undefined;
  function begin(id: number) {
    const refs = context.references();
    current = { id, previews: [], task: context.task(), refs, accepted: false, near: false };
    if (!refs.length) promote(current);
  }
  function promote(reading: Reading) {
    if (!reading.accepted && reading.task === context.task()) {
      reading.accepted = true;
      accept(reading.id);
    }
  }
  function updateRefs(reading: Reading) {
    if (!reading.accepted) {
      for (const text of context.references()) if (!reading.refs.includes(text)) reading.refs.push(text);
    }
  }
  function near(id: number) {
    if (current?.id !== id || !current.refs.length) return;
    updateRefs(current);
    current.near = true;
    promote(current);
  }
  function text(raw: string, id: number, final: boolean): string | undefined {
    const reading = current;
    if (!reading || reading.id !== id) return;
    if (final) current = undefined;
    if (!reading.refs.length) return raw;
    if (!reading.accepted && reading.task !== context.task()) return;
    updateRefs(reading);
    const spoken = reading.refs.join("");
    if (!raw.trim() || isPlaybackEcho(raw, spoken)) return reading.accepted && final ? "" : undefined;
    if (!final && reading.near) reading.previews = [...reading.previews.slice(-3), normalize(raw)];
    const clean = removeGreeting(raw, reading.refs, reading.near, reading.previews);
    if (reading.near && containsSpeakerTail(clean, reading.refs)) {
      return final ? "" : undefined;
    }
    if (!reading.accepted && !final) {
      const kind = diveIntent(clean).kind;
      if (!["pause", "stop", "exit", "resume"].includes(kind)) {
        const words = normalize(clean);
        if (words.length < 5) return;
        // Intermediate ASR often revises multiple syllables. Near speech
        // is handled immediately above. Without it, wait for more evidence
        // if most syllables already align with the output.
        const source = normalize(spoken);
        for (let i = 0; i + words.length <= source.length; i++) {
          let same = 0;
          for (let j = 0; j < words.length; j++) if (source[i + j] === words[j]) same++;
          if (same >= 0.68 * words.length) return;
        }
      }
    }
    if (!reading.accepted && final && normalize(clean).length <= 2 && diveIntent(clean).kind === "unclear") return;
    promote(reading);
    return reading.accepted ? clean : undefined;
  }
  return { begin, near, text, reset() { current = undefined; } };
}
