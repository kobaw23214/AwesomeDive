import MarkdownIt from "markdown-it";

export type PlaybackState = "loading" | "ready" | "talking" | "unavailable" | "error";

// Only extract prose. Never render HTML, follow links or read code blocks aloud.
const markdown = new MarkdownIt({ html: true });
export function sentences(source: string) {
  const parts: string[] = [];
  for (const block of markdown.parse(source, {})) {
    if (block.type !== "inline") continue;
    let text = "";
    for (const token of block.children ?? []) {
      if (token.type === "text") text += token.content;
      if (token.type === "softbreak" || token.type === "hardbreak") text += "\n";
      // Preserve short key names such as F11, but skip inline commands and paths.
      if (token.type === "code_inline" && /^[\p{L}\p{N}+-]{1,32}$/u.test(token.content)) text += token.content;
    }
    text = text.replace(/!\[[^\]]*]\([^)]*\)/g, " ")
      .replace(/(?:\w+:\/\/|www\.|data:)[^\s，。！？；、）]+/gi, " ")
      .replace(/[ \t]+/g, " ").trim();
    for (const sentence of text.split(/\n+|(?<=[。！？；])|(?<=[.!?;])\s+/)) {
      // Some engines stall on long utterances. Avoid breaking a surrogate pair.
      let chunk = "";
      const zh = /[\u3400-\u9fff]/.test(sentence);
      const flush = () => {
        if (/[\p{L}\p{N}]/u.test(chunk)) parts.push(chunk.trim());
        chunk = "";
      };
      for (const char of sentence) {
        chunk += char;
        if (chunk.length >= (zh ? 42 : 112) || (chunk.length >= (zh ? 12 : 55) && /[\s,，：、]/.test(char))) flush();
      }
      flush();
    }
  }
  return parts;
}

