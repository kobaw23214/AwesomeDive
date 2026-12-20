// The shell is keyed by the saved language. Copy is selected synchronously
// while rendering, including callbacks outside the Leptos reactive owner.
// Never run translation over user content or model responses.
use std::cell::Cell;
thread_local! {static ENGLISH: Cell<bool> = const {Cell::new(false)};}

pub fn english() -> bool {
    ENGLISH.get()
}
pub fn tr(zh: &'static str, en: &'static str) -> &'static str {
    if english() { en } else { zh }
}

pub fn set(english: bool) {
    ENGLISH.set(english);
    if let Some(root) = leptos::prelude::document().document_element() {
        let _ = root.set_attribute("lang", if english { "en" } else { "zh-CN" });
    }
}
pub fn initial() -> bool {
    let en = leptos::prelude::document()
        .document_element()
        .and_then(|root| root.get_attribute("lang"))
        .as_deref()
        == Some("en");
    set(en);
    en
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn copy_is_bilingual_and_defaults_to_chinese() {
        assert_eq!(tr("设置", "Settings"), "设置");
        ENGLISH.set(true);
        assert_eq!(tr("设置", "Settings"), "Settings");
        ENGLISH.set(false);
    }
}
