//! Desktop UI language is scoped to an engine instance. Only built-in copy
//! goes through this catalog. User words, model output, screen labels, task
//! references and protocol fields must never be translated by matching text.
#[derive(Clone, Copy, Default)]
pub(crate) enum Language {
    #[default]
    Chinese,
    English,
}

impl Language {
    pub fn english(self) -> bool {
        matches!(self, Self::English)
    }

    pub fn text(self, zh: &'static str) -> &'static str {
        if self.english() {
            english(zh).unwrap_or(zh)
        } else {
            zh
        }
    }

    // API errors and worker replies must not become a reflection channel for
    // credentials, upstream payloads or machine paths. The English fallback
    // deliberately has no interpolation.
    pub fn error(self, text: &str) -> String {
        if self.english() {
            english(text)
                .unwrap_or(
                    "The request could not be completed. Check the current task and try again.",
                )
                .into()
        } else {
            text.to_owned()
        }
    }
}

// Compile-check both templates, including all interpolation arguments.
// Avoid replacing substrings in a completed message that contains user data.
macro_rules! localized {
    ($lang:expr, $zh:literal, $en:literal $(, $arg:expr)* $(,)?) => {
        if $lang.english() { format!($en $(, $arg)*) } else { format!($zh $(, $arg)*) }
    };
}
pub(crate) use localized;

fn english(text: &str) -> Option<&'static str> {
    Some(match text {
        // Session, mode and approval
        "本机对话已停止。" => "This local session has ended.",
        "对话已暂停，请先唤醒对话。" => {
            "The conversation is paused. Wake it before continuing."
        }
        "当前没有正在执行的操作。" => "No desktop task is running.",
        "无效的本机口令。" => "Invalid local command.",
        "请用简短的文字描述你的问题或任务。" => {
            "Enter a short question or task description."
        }
        "本机执行引擎不可用。" => "The local execution engine is unavailable.",
        "请勿在对话中输入 API Key。" => "Do not enter your API key in the conversation.",
        "请先核对会话和任务状态。" => "Check the session and task status first.",
        "当前无法恢复，请先核对会话和任务状态。" => {
            "Unable to resume. Check the session and task status."
        }
        "这项待办已变化，请核对最新状态。" => {
            "The pending task has changed. Check its latest status."
        }
        "请先暂停当前操作。" => "Pause the current operation first.",
        "已有 8 项待办，请先处理一项。" => {
            "There are already 8 pending tasks. Resolve one first."
        }
        "正在等上一步结束，请稍后再保存待办。" => {
            "Wait for the current step to finish before saving this task for later."
        }
        "请在本机界面确认当前这一步。" => "Approve this step in the local app.",
        "有多项待办，请说明要取消的任务编号。" => {
            "There are several pending tasks. Give the number of the one to cancel."
        }
        "当前任务与会话限制冲突。请先核对目标和限制。" => {
            "This task conflicts with a session restriction. Check the target and restrictions first."
        }
        "没有修改原来的限制。请具体说明希望更改哪一项要求。" => {
            "The existing restrictions are unchanged. Which requirement do you want to change?"
        }
        "这份任务的限制较多，请整理成完整要求再继续。" => {
            "This task has many restrictions. Restate the full request before continuing."
        }
        "待办与当前会话限制冲突，请先核对目标和限制。" => {
            "This pending task conflicts with a session restriction. Check the target and restrictions first."
        }
        "任务和会话限制较多，请先整理要求。" => {
            "There are too many task and session restrictions. Please consolidate them first."
        }
        "会话限制较长，请保留现有限制并简短说明新要求。" => {
            "The session restrictions are lengthy. Keep the existing restrictions and summarize the new request."
        }
        "追加要求过多，请先完成当前操作。" => {
            "Too many additions. Finish the current task first."
        }
        "当前不支持只共享指定区域。已停止本次会话的新模型请求。如只需问答，请重新开始会话并在提问前选择“不读屏”。" => {
            "Region-only sharing is unavailable. New model requests have stopped for this session. To chat without screen access, start a new session and select the no-screen mode first."
        }
        "已停止本次会话的新模型请求。已经发出的请求可能仍在处理，费用以服务方记录为准。" => {
            "New model requests have stopped for this session. Previous requests may still be processing. Check your provider for billing details."
        }
        "当前只接受键盘确认，请在本机界面操作。" => {
            "Keyboard confirmation only. Approve in the local app."
        }
        "正在核对新指令，请稍后再确认。" => {
            "Checking your latest instruction. Wait before approving."
        }
        "这份确认已经失效，请重新核对。" => {
            "This approval has expired. Review the step again."
        }
        "已恢复语音确认。" => "Voice confirmation is enabled again.",
        "请等当前任务停止后再更换模式。" => {
            "Wait for the current task to stop before switching modes."
        }
        "请说明要确认的操作和对象。若有待确认步骤，请在确认栏选择。" => {
            "Specify the action and target. For a pending step, use the approval panel."
        }
        "刚才已收到相同内容，没有重复执行。若要再做一次，请说明目标和次数。" => {
            "The same instruction was already received and was not repeated. To repeat it, specify the target and number of repetitions."
        }
        "上次操作的结果还不确定，暂不重复发送。请先核对结果，或说明要检查哪一项。" => {
            "The last result is uncertain. I won’t repeat the action. Check the result or tell me what to verify."
        }
        "操作已暂停。" => "Operation paused.",
        "继续操作。" => "Resuming the operation.",
        "操作已停止。" => "Operation stopped.",
        "已停止发送后续操作。" => "No further actions will be sent.",
        "这份任务已取消，未继续操作。" => {
            "Task canceled. No further actions were taken."
        }
        "已调整当前任务的反馈方式。" => "Feedback updated for this task.",
        "已停止播报。" => "Readout stopped.",
        "对话已暂停。" => "Conversation paused.",
        "已暂停。要取消当前操作，请说“取消任务”。" => {
            "Paused. Say “stop” to cancel the operation."
        }
        "已追加要求。" => "Requirement added.",
        "已更新目标。" => "Goal updated.",
        "任务仍暂停。" => " The task is still paused.",
        // Clarification and task selection
        "你想打开什么？" => "What would you like to open?",
        "你想关闭哪个目标？" => "What would you like to close?",
        "要选哪个目标？请补充名称或位置。" => {
            "Which item should I select? Give its name or location."
        }
        "你想补充当前任务，还是改成新的目标？" => {
            "Are you adding to the current task or changing the goal?"
        }
        "请再说一下要操作的目标名称或位置。" => {
            "What is the target’s name or location?"
        }
        "要继续哪个目标？请补充原来的要求和仍需遵守的限制。" => {
            "Which task should I resume? Restate the original request and any restrictions that still apply."
        }
        "有多项未完成。请指明要处理哪项，例如任务编号或原要求。" => {
            "Several tasks are unfinished. Specify a task number or its original request."
        }
        "请核对是否指这项待办。" => "Do you mean this pending task?",
        "找不到指定的待办，请重新说明任务和限制。" => {
            "Pending task not found. Restate the task and restrictions."
        }
        "未能核实要继续的任务。请确认编号或重新说明目标。" => {
            "I couldn’t identify the task to resume. Confirm its number or restate the goal."
        }
        "前后选项顺序无法核实。请告诉我想选的名称，我会重新核对。" => {
            "I can’t verify the order of the choices. Name the item so I can check again."
        }
        "标签页已变化或存在同名项。请先切回要继续的文档，确认当前版本和目标位置。" => {
            "The tab changed or another tab has the same name. Switch back to the document and check the version and position."
        }
        "无法确认当前窗口是否是原来的目标。请先切回要继续的窗口，再告诉我。" => {
            "I can’t verify that this is the original window. Switch back to it and let me know."
        }
        // Provider and protocol errors
        "模型回复格式无法确认，未发送后续操作。" => {
            "The model response was invalid. No further actions were sent."
        }
        "还不能确定你指的对象，请补充一下目标或位置。" => {
            "I can’t identify the target yet. Specify its name or position."
        }
        "任务状态已变化，没有执行这条指令。" => {
            "The task state changed. This instruction was not executed."
        }
        "请填写有效的 HTTPS 模型地址，HTTP 只支持本机。" => {
            "Enter a valid HTTPS model URL. HTTP is allowed only for localhost."
        }
        "无法连接模型服务，请检查网络和模型地址。" => {
            "Could not reach the model service. Check the network and model URL."
        }
        "模型响应超时，没有发送后续操作。" => {
            "The model timed out. No further actions were sent."
        }
        "模型服务拒绝访问，请检查 API Key 和模型权限。" => {
            "Model access denied. Check the API key and model permissions."
        }
        "没有找到模型接口，请检查地址和模型名称。" => {
            "Model endpoint not found. Check the URL and model name."
        }
        "模型服务繁忙或额度不足，请稍后再试。" => {
            "The service is busy or out of quota. Try again later."
        }
        "模型不支持本次请求，请检查模型名称、图像支持和思考参数。" => {
            "The model rejected the request. Check the model name, image support and reasoning settings."
        }
        "模型服务暂时不可用，请稍后再试。" => {
            "The model service is temporarily unavailable. Try again later."
        }
        "请先配置有效的模型名称。" => "Set a valid model name first.",
        "请核对 API Key 格式。" => "Check the API key format.",
        // Desktop and input boundaries
        "无法获取当前桌面，请检查本机授权和前台窗口。" => {
            "Could not capture the desktop. Check local permissions and the foreground window."
        }
        "收起助手后前台目标已改变或检测到本机操作，未继续输入。请确认要操作的窗口。" => {
            "The foreground changed or local input was detected after the panel closed. Input stopped. Confirm the target window."
        }
        "助手主窗口仍在显示，未继续输入。请先收起主窗口。" => {
            "Input stopped because the assistant panel is still visible. Collapse it first."
        }
        "目标窗口已发生变化，已停止后续输入。" => {
            "The target window changed. Further input stopped."
        }
        "无法确认上一次输入的结果，已停止且不会重复操作。" => {
            "The last input could not be verified. I stopped and won’t repeat it."
        }
        "本机未执行这个动作，请检查目标和桌面权限。" => {
            "The action did not run. Check the target and desktop permissions."
        }
        "本段执行时间已用完。进度已保留，说“继续”后会重新核对，再处理剩余部分。" => {
            "Time limit reached. Progress is saved. Say “resume” to recheck the screen and resume."
        }
        "确认后目标或画面已变化，本步没有执行。请核对后再继续。" => {
            "The target or screen changed after approval. This step did not run. Check before continuing."
        }
        "当前只允许查看或预览，未发送操作。请明确要执行的内容或切换模式。" => {
            "View or preview only. No action was sent. Specify what to do or switch modes."
        }
        "重新查看后仍未确认目标状态。已阻止重复的操作，没有再次输入。" => {
            "The target state is still uncertain. I blocked a duplicate action."
        }
        "暂时无法确认画面是否已更新，已暂停后续操作。确认就绪后可以说“继续”。" => {
            "I can’t verify the screen update yet. Actions are paused. Say “resume” when ready."
        }
        "目标应用已在前台，重新查看后仍未找到下一步入口，没有再次启动。" => {
            "The app is already in front. I couldn’t find the next control and did not launch it again."
        }
        "Windows 暂时没有指定接收输入的窗口。" => {
            "Windows has not assigned an input window yet."
        }
        "当前窗口已隐藏或最小化。" => "The current window is hidden or minimized.",
        "读屏期间前台窗口发生了切换。" => {
            "The foreground window changed during capture."
        }
        "当前仍是助手自己的窗口，尚未切回操作目标。" => {
            "The assistant is still in front. The target window has not regained focus."
        }
        "暂时无法核实前台窗口的身份或范围。" => {
            "I can’t verify the foreground window’s identity or bounds."
        }
        "目标窗口的权限高于当前客户端。" => {
            "The target window has higher privileges than the client."
        }
        "当前窗口开启了系统屏幕保护限制。" => {
            "The system protects this window from capture."
        }
        "当前窗口涉及敏感输入，请在本机处理。" => {
            "This window contains sensitive input. Continue locally."
        }
        "当前窗口只允许查看。" => "This window is view-only.",
        "当前窗口属于另一个用户。" => "The current window belongs to another user.",
        "当前窗口属于另一个系统会话。" => {
            "The current window belongs to another system session."
        }
        "上一步的目标窗口已关闭，未向后面的窗口发送操作。" => {
            "The previous target closed. No action was sent to the window behind it."
        }
        "检测到本机键鼠活动，已暂停操作。" => {
            "Local keyboard or mouse activity detected. Actions paused."
        }
        "暂时无法确认哪个窗口可以接收输入。" => {
            "I can’t verify which window can receive input."
        }
        "窗口操作已完成，但还无法核实后续操作的目标。请确认要继续的窗口。" => {
            "The window action finished, but I can’t verify the next target. Confirm which window to use."
        }
        "上一步已发送，画面仍在变化，后面的点击尚未执行。" => {
            "The last action was sent. The screen is still changing, so further clicks are on hold."
        }
        "点击已发送一次，但未能核实对应计数恰好增加一次。已暂停后续操作，请核对该项。" => {
            "One click was sent, but I can’t verify that the count increased by one. Actions paused. Check this item."
        }
        "重新读屏后仍无法区分要点的控件，请补充所在行或位置。" => {
            "I still can’t distinguish the controls. Specify the row or position."
        }
        "未能核实这一步的目标，已停止点击。" => {
            "I couldn’t verify the target for this step. Clicking stopped."
        }
        "还没有核实全部要求，已保留进度，没有重复操作。" => {
            "Some requirements are still unverified. Progress is saved. No action was repeated."
        }
        "确认后重新读屏仍未取得控件，未发送这一步。" => {
            "The control is still unavailable after approval. This step was not sent."
        }
        "检测到本机键鼠活动，这一步没有执行。请接手，准备好后说“继续”。" => {
            "Local input detected. This step did not run. Take over and say “resume” when ready."
        }
        "操作依据的画面已过期，本步未发送。请核对当前画面后继续。" => {
            "The previous view expired. This step was not sent. Check the current screen before continuing."
        }
        // Progress and receipts
        "已核实原窗口最大化。" => "Verified the window is maximized.",
        "已核实原窗口最小化。" => "Verified the window is minimized.",
        "已核实原窗口关闭。" => "Verified the window closed.",
        "已发送按键，正在核对画面。" => "Keystroke sent. Checking the screen.",
        "已发送点击，正在核对画面。" => "Click sent. Checking the screen.",
        "已发送文字输入，正在核对画面。" => "Text input sent. Checking the screen.",
        "已执行一步，正在核对画面。" => "Step executed. Checking the screen.",
        "这一步没有执行，正在检查其他可用路径。" => {
            "This step did not run. Checking other options."
        }
        "目标窗口原已最大化，未发送操作。" => {
            "The window was already maximized. No action was sent."
        }
        "停止或改口后收到回执，原窗口已最大化。" => {
            "A late receipt confirmed that the window was maximized."
        }
        "停止或改口后收到回执，原窗口已最小化。" => {
            "A late receipt confirmed that the window was minimized."
        }
        "停止或改口后收到回执，原窗口已关闭。" => {
            "A late receipt confirmed that the window closed."
        }
        "上一步输入已送达，实际效果还未核实。未自动撤销或重试。" => {
            "Input was delivered, but the effect is unverified. No automatic undo or retry."
        }
        "上一步未收到明确结果，请核实后再操作。" => {
            "The last result is unclear. Check before continuing."
        }
        "已关闭目标窗口。" => "Target window closed.",
        "已将目标窗口最大化。" => "Target window maximized.",
        "已将目标窗口最小化。" => "Target window minimized.",
        // Marking and window inventory
        "未能清除标注。" => "Could not clear annotations.",
        "已取消这次标注。" => "Annotation canceled.",
        "已移除指定的指示圈，其他标注未改动。" => {
            "The selected outline was removed. Other annotations were unchanged."
        }
        "已移除指定的标注文字，其他标注未改动。" => {
            "The selected label was removed. Other annotations were unchanged."
        }
        "已移除指定的标注。" => "The selected annotation was removed.",
        "请说明要移除哪一个标注，例如第一个指示圈，或它旁边的文字。" => {
            "Which annotation should I remove? For example, the first outline or its label."
        }
        "无法核实原标注是否还在。请重新指出位置。" => {
            "I can’t verify the earlier annotation. Point out the location again."
        }
        "没有在原画面上标注。画面可能已变化，请重新定位。" => {
            "No annotation was placed. The view may have changed. Locate the target again."
        }
        "没有取得可核实的窗口清单，无法确定全部打开项目。未切换窗口。" => {
            "I couldn’t verify the list of open windows. No window was switched."
        }
        // Task history and progress
        "当前任务还没有可核对的操作回执。" => {
            "No action receipts yet for this task."
        }
        "这项任务最近的操作回执（最多 8 条）" => {
            "Recent actions for this task (up to 8)"
        }
        "使用控件" => "Activate control",
        "点击" => "Click",
        "双击" => "Double-click",
        "右击" => "Right-click",
        "输入文字" => "Enter text",
        "按键" => "Keystroke",
        "拖动" => "Drag",
        "移动指针" => "Move pointer",
        "滚动" => "Scroll",
        "请求关窗" => "Request closing the window",
        "请求最大化" => "Request maximizing the window",
        "请求最小化" => "Request minimizing the window",
        "操作" => "Action",
        "已核实窗口关闭" => "window closure verified",
        "已核实窗口最小化" => "window minimization verified",
        "已核实窗口最大化" => "window maximization verified",
        "输入已送达，之后已重新观察" => "input delivered and screen rechecked",
        "输入已送达，还没有后续画面" => "input delivered, no follow-up view yet",
        "未执行" => "not executed",
        "结果不明，需核对" => "unclear result, verification needed",
        "仅凭输入已送达，无法判断目标是否达成。" => {
            "Input delivery alone does not confirm the goal was achieved."
        }
        "尚无操作回执" => "No action receipts yet",
        "核实窗口变化" => "verified window changes",
        "输入送达" => "inputs delivered",
        "结果不明" => "unknown results",
        "已暂停" => "Paused",
        "等你补充" => "Needs details",
        "部分完成" => "Partly completed",
        "结果待核对" => "Needs verification",
        "到达执行上限" => "Execution limit reached",
        "已停止" => "Stopped",
        "操作受阻" => "Blocked",
        // Review and inventory
        "指令或目标已变化，已停止后续点击。请核对已发送的步骤。" => {
            "The instruction or target changed. Clicking stopped. Check the steps already sent."
        }
        "关闭当前窗口" => "Close the current window",
        "最小化当前窗口" => "Minimize the current window",
        "最大化当前窗口" => "Maximize the current window",
        "上" => "up",
        "下" => "down",
        "移动到" => "Move to",
        "当前桌面" => "Current desktop",
        "（已最小化）" => " (minimized)",
        "（已选中）" => " (selected)",
        "个窗口" => "windows",
        "个文件夹视图" => "folder views",
        "个标签页" => "tabs",
        "只取得部分清单，可能还有未核实的项目。" => {
            " Only a partial list is available. Some items may be missing."
        }
        "按窗口和标签分别列出，同名项目未合并。仅依据可核实的显示名称，未切换窗口。" => {
            "Windows and tabs are listed separately, including duplicate names. Only verified display names are shown. No windows were switched."
        }
        _ => return None,
    })
}
