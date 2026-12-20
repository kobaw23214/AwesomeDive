use serde::{Deserialize, Deserializer, Serialize};

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Config {
    pub base_url: String,
    pub model: String,
    pub vision_model: String,
    // Credentials are supplied by the local vault. They never go into the UI DTO.
    #[serde(skip_serializing)]
    pub api_key: String,
    pub thinking: bool,
}

/// Blocking native transport. The host must bound its own IPC timeout, re-check
/// the target on every input and consume each observation at most once. An IPC
/// error after sending an action is treated as unknown and is never retried.
pub trait Desktop: Send + Sync {
    fn observe(&self, task: &str, control: bool) -> Result<Observation, String>;
    fn act(&self, task: &str, observation_id: &str, action: &Action) -> Result<Receipt, String>;
    fn release(&self, _task: &str) {}
    fn inventory(&self, _task: &str, _scope: &str) -> Result<Observation, String> {
        Err("当前客户端不支持窗口清单。".into())
    }
    fn annotate(&self, _observation: &str, _marks: &[Mark]) -> Result<(), String> {
        Err("当前桌面不支持屏幕标注。".into())
    }
    /// Model-guided removal must be bound to the original observation.
    /// An older worker must not fall back to clearing both layers.
    fn erase_marks(
        &self,
        _observation: &str,
        _id: Option<&str>,
        _part: &str,
    ) -> Result<(), String> {
        Err("当前桌面不支持按图层移除标注。".into())
    }
    fn clear_marks(&self, _id: Option<&str>) -> Result<(), String> {
        Err("当前桌面不支持屏幕标注。".into())
    }
}

/// Native finding about the input binding, independent of pixel availability.
/// Keep this a closed vocabulary: unknown diagnostic text must never reach a
/// prompt, event, or the conversation. Older workers send no reason.
#[derive(Clone, Copy, Default, Hash, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ForegroundReason {
    #[default]
    #[serde(rename = "")]
    Unspecified,
    NoForeground,
    Hidden,
    Changed,
    OwnProcess,
    Unavailable,
    Elevated,
    Protected,
    Sensitive,
    ViewOnly,
    OtherUser,
    OtherSession,
    TargetClosed,
    UserInput,
    #[serde(other)]
    Unknown,
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Observation {
    pub id: String,
    pub image: String,
    pub foreground: String,
    #[serde(deserialize_with = "nullable")]
    pub foreground_reason: ForegroundReason,
    /// Per-task equality token only. Exclude from prompts, records and events.
    #[serde(skip_serializing)]
    pub focus_token: String,
    pub title: String,
    pub state: String,
    pub width: i64,
    pub height: i64,
    pub nodes: Vec<Node>,
}

// Nullable .NET properties on the private pipe are equivalent to missing values.
fn nullable<'de, D: Deserializer<'de>, T: Deserialize<'de> + Default>(
    de: D,
) -> Result<T, D::Error> {
    Option::<T>::deserialize(de).map(Option::unwrap_or_default)
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Node {
    pub r#ref: String,
    pub role: String,
    pub name: String,
    #[serde(
        deserialize_with = "nullable",
        skip_serializing_if = "String::is_empty"
    )]
    pub state: String,
    #[serde(deserialize_with = "nullable", skip_serializing_if = "Vec::is_empty")]
    pub bounds: Vec<i64>,
    #[serde(deserialize_with = "nullable", skip_serializing_if = "Vec::is_empty")]
    pub actions: Vec<String>,
}

fn zero(n: &i64) -> bool {
    *n == 0
}

#[derive(Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct Action {
    pub kind: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub r#ref: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub text: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub key: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub direction: String,
    #[serde(skip_serializing_if = "zero")]
    pub steps: i64,
    pub x: i64,
    pub y: i64,
    #[serde(skip_serializing_if = "zero")]
    pub to_x: i64,
    #[serde(skip_serializing_if = "zero")]
    pub to_y: i64,
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Receipt {
    pub status: String,
    pub effect: String,
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Event {
    pub kind: String,
    pub turn: i64,
    pub text: String,
    pub stage: String,
    pub ms: i64,
    pub count: i64,
    // When the response arrives in one chunk we have only total request time.
    pub output_tokens: u32,
    pub generation_ms: u64,
    /// Keep the answer in history, without an interrupting preview or TTS.
    pub quiet: bool,
}

impl Event {
    pub(crate) fn new(kind: &str, turn: i64, stage: &str, text: &str) -> Self {
        Self {
            kind: kind.into(),
            turn,
            text: text.into(),
            stage: stage.into(),
            ..Self::default()
        }
    }
    pub(crate) fn elapsed(mut self, start: std::time::Instant) -> Self {
        self.ms = start.elapsed().as_millis() as i64;
        self
    }
    pub(crate) fn count(mut self, n: i64) -> Self {
        self.count = n;
        self
    }
}

/// Screen-pixel bounds refer only to the observation used to generate this set.
/// Never converted to native input or document edits.
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Mark {
    pub id: String,
    pub x: u32,
    pub y: u32,
    pub w: u32,
    pub h: u32,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub text: String,
}
