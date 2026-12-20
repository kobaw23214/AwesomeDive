// Read at dispatch time. The page stays alive across language changes.
export function copy(zh: string, en: string): string {
  return typeof document !== "undefined" && document.documentElement?.lang === "en" ? en : zh;
}
