//! In-process, per-session conversation and desktop execution.
//! Only a Desktop implementation has native input privileges.
mod context;
mod language;
mod model;
mod policy;
mod prompts;
mod questions;
mod types;
pub use types::*;

mod desktop;
mod evidence;
mod ground;
mod guard;
mod inventory;
mod marks;
mod session;
mod workflow;

pub use session::Engine;
