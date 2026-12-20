// Only the explicit three-clip voice test writes this bounded timing report.
// No speech, conversation text, account, API response or screen is persisted.
use crate::{INVALID, Result};
use awesome_engine::Event;
use serde_json::{Value, json};
use std::{
    fs::File,
    io::Write,
    path::Path,
    sync::{Arc, Mutex},
    time::Instant,
};
pub struct Check {
    file: Mutex<File>,
    base: Instant,
}
impl Check {
    pub fn new(path: &Path, thinking: bool, heat: Value) -> Result<Arc<Self>> {
        let mut temp = tempfile::NamedTempFile::new_in(path).map_err(|_| INVALID)?;
        temp.flush().map_err(|_| INVALID)?;
        let file = temp
            .persist(path.join("voice-check.jsonl"))
            .map_err(|_| INVALID)?;
        let this = Arc::new(Self {
            base: Instant::now(),
            file: Mutex::new(file),
        });
        this.record(json!({"event":"open","thinking":thinking,"warm":heat["warm"],"preheat_ms":heat["ms"],"backend":heat["backend"]}));
        Ok(this)
    }
    fn record(&self, mut v: Value) {
        if let Ok(mut f) = self.file.lock() {
            v["ms"] = json!(self.base.elapsed().as_millis());
            let _ = writeln!(f, "{v}");
        }
    }
    pub fn mark(&self, id: &str, key: &str, gap: Option<u64>) -> Result<()> {
        if !matches!(id, "1" | "2" | "3")
            || !matches!(
                key,
                "ready"
                    | "start"
                    | "end"
                    | "asr"
                    | "audio"
                    | "finish"
                    | "error"
                    | "underrun"
                    | "buffered"
                    | "stream"
            )
        {
            return Err(INVALID.into());
        }
        if key == "underrun" {
            self.record(json!({"event":key,"id":id,"gap_ms":gap.unwrap_or(0)}))
        } else {
            self.record(json!({"event":key,"id":id}))
        }
        Ok(())
    }
    pub fn engine(&self, ev: &Event) {
        match ev.kind.as_str(){
            "metric"=>self.record(json!({"event":"model","turn":ev.turn,"duration":ev.ms,"stage":ev.stage,"outcome":ev.text})),
            "answer"=>self.record(json!({"event":"answer","turn":ev.turn,"eight":ev.text.contains(['八','8'])})),
            "timing"|"error"|"intent"=>self.record(json!({"event":ev.kind,"stage":ev.stage,"turn":ev.turn,"duration":ev.ms})),
            _=>{}
        }
    }
    pub fn speech(&self, data: &Value) {
        if data["done"] == true || data["error"].is_string() {
            self.record(json!({"event":"synthesis","backend":data["backend"],"chunks":data["chunks"],"prefill":data["prefill_ms"],"samples":data["samples"],"first_pcm":data["first_ms"],"duration":data["elapsed_ms"],"load":data["load_ms"],"ok":data["done"]==true}));
        }
    }
    pub fn preset(&self, q: &Value) {
        self.record(
            json!({"event":"preset","voice":q["voice"],"style":q["style"],"rate":q["rate"]}),
        );
    }
    pub fn end(&self) {
        self.record(json!({"event":"closed"}));
    }
    pub fn accepted(text: &str) -> bool {
        let normalized: String = text
            .chars()
            .filter(|c| !c.is_whitespace() && !"，,？?。！!.".contains(*c))
            .map(|c| match c {
                '三' | '３' => '3',
                '五' | '５' => '5',
                c => c,
            })
            .collect();
        normalized == "3加5等于几"
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn clips_only() {
        assert!(super::Check::accepted("三加 5 等于几？"));
        assert!(!super::Check::accepted("三加 5 等于几？顺便打开桌面。"));
    }
}
