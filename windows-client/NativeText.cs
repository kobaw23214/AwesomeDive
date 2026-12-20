using System;
using System.Text.Json;

namespace Pogo.WindowsClient;

// The host owns the preference. Do not change process culture: UI automation,
// wire values, user input, transcript lines and app labels keep their original text.
internal static class NativeText
{
    private static volatile bool english = Environment.GetEnvironmentVariable("AWESOMEDIVE_UI_LANG") == "en";
    internal static bool English => english;

    internal static void SetLanguage(JsonElement command)
    {
        command.Fields("id cmd language");
        english = command.Key("language") switch
        {
            "en" => true,
            "zh-CN" => false,
            _ => throw Wire.Invalid()
        };
    }

    // Keep the original events in the ring buffer so an active connection can
    // change languages without resetting its status, transcript or permissions.
    internal static string Detail(string value)
    {
        if (!English || value.StartsWith("Agent ", StringComparison.Ordinal)) return value;
        const string retry = " 秒后重试，不会继续此前任务。";
        if (value.EndsWith(retry, StringComparison.Ordinal) &&
            int.TryParse(value[..^retry.Length], out int seconds))
            return $"Retrying in {seconds} s. Previous tasks will not resume.";
        string translated = T(value);
        if (translated != value || !value.Contains('、')) return translated;
        // A generated permission list contains only known verb labels. Never
        // rewrite punctuation or translate individual words in arbitrary data.
        var labels = value.Split('、');
        for (int i = 0; i < labels.Length; ++i)
        {
            string verb = T(labels[i]);
            if (verb == labels[i]) return value;
            labels[i] = verb;
        }
        return string.Join(", ", labels);
    }

    internal static string Status(string value)
    {
        if (!English) return value;
        const string disconnected = "未连接 · ", offline = "  当前未连接。";
        const string lost = "管理连接中断，", retry = " 秒后重试。原任务不会恢复。";
        if (value.StartsWith(disconnected, StringComparison.Ordinal))
            return "Disconnected · " + value[disconnected.Length..].Replace("\n设备 ", "\nDevice ", StringComparison.Ordinal);
        if (value.StartsWith(lost, StringComparison.Ordinal) && value.EndsWith(retry, StringComparison.Ordinal) &&
            int.TryParse(value[lost.Length..^retry.Length], out int seconds))
            return $"Connection lost. Retrying in {seconds} s. The previous task will not resume.";
        if (value.EndsWith(offline, StringComparison.Ordinal)) return T(value[..^offline.Length]) + " Disconnected.";
        return T(value);
    }

    internal static string DocumentLabel(string label) =>
        English && label.StartsWith("单元格 ", StringComparison.Ordinal) ? "Cell " + label[4..] : T(label);

    // Only client-authored strings are passed through this catalog.
    internal static string T(string text) => !English ? text : text switch
    {
        // Connection, access and task events
        "已锁屏或切换会话，窗口授权已撤销。" => "Window access was revoked because the screen locked or the session changed.",
        "已按本机要求停止控制。" => "Control stopped on this PC.",
        "授权时间已到，已停止控制。" => "Access expired. Control stopped.",
        "窗口状态、权限或位置发生变化，已停止控制。" => "Control stopped because the window state, permissions or position changed.",
        "无法使用已保存的设备凭据。请先在服务端解绑，再移除本机凭据。" => "Saved credentials are unavailable. Unpair this device on the server before removing them here.",
        "请向管理员核对网关地址和证书指纹。配对后，私钥由 Windows 保管。" => "Verify the gateway address and certificate fingerprint with your administrator. Windows stores the private key after pairing.",
        "上一个窗口操作仍在结束，请稍后核对。" => "The previous window action is still finishing. Review it shortly.",
        "已核对操作" => "Action reviewed",
        "用户已在本机确认操作生效" => "The user confirmed the result on this PC.",
        "已记录人工核对结果。连接后可直接发起新任务。" => "Review recorded. You can start a new task after connecting.",
        "未能保存核对结果。请重新打开客户端检查，切勿重复提交。" => "Could not save the review. Reopen the app to check the result. Do not submit again.",
        "请先解锁本机控制台。" => "Unlock this PC first.",
        "本次连接允许桌面概览" => "Desktop overview enabled for this connection",
        "配对账号可在网页预览所有显示器。实时任务可向所选模型发送桌面画面，可能包含其他应用和通知。" => "The paired account can preview all displays on the web. Live tasks may send desktop images, including other apps and notifications, to the selected model.",
        "本次连接允许桌面感知" => "Desktop awareness enabled for this connection",
        "仅网页明确选择后在本机分析桌面，只发送已核验的目标窗口。" => "Local desktop analysis requires explicit selection on the web. Only the verified target window is sent.",
        "允许查询、切换应用，启动记事本及操作前台窗口" => "Can list and switch apps, start Notepad and control the foreground window",
        "允许查询应用和只读共享前台窗口" => "Can list apps and share the foreground window in read-only mode",
        "开始配对" => "Start pairing",
        "正在核验服务器证书…" => "Checking the server certificate…",
        "等待两端确认，有效期最多 5 分钟。" => "Waiting for both sides to confirm. The code expires within 5 minutes.",
        "配对完成" => "Paired",
        "正在连接…" => "Connecting…",
        "管理已连接，桌面锁定期间不能操作。" => "Connected. Control is unavailable while the desktop is locked.",
        "管理已连接，等待新任务。" => "Connected. Waiting for a new task.",
        "已连接，将逐次确认窗口。" => "Connected. Each window access request requires approval.",
        "配对或连接已取消，可能已超时。" => "Pairing or connection was canceled or timed out.",
        "请检查 HTTPS 网关地址、本机别名和 64 位服务器证书指纹。" => "Check the HTTPS gateway address, device name and 64-character certificate fingerprint.",
        "无法使用设备密钥或证书，请检查 Windows 用户、证书期限和网关配置。" => "Device key or certificate unavailable. Check your Windows account, certificate expiry and gateway settings.",
        "配对未完成。请检查地址、指纹、配对码和有效期。" => "Pairing failed. Check the address, fingerprint, pairing code and expiry.",
        "连接已结束。已撤销本次授权，请确认网关和证书后重新连接。" => "Disconnected. Access revoked. Check the gateway and certificate before reconnecting.",
        "已断开连接" => "Disconnected",
        "网页正在预览屏幕" => "Web preview active",
        "共享所有显示器，可在托盘立即断开。" => "Sharing all displays. Disconnect immediately from the system tray.",
        "网页屏幕预览已结束" => "Web preview ended",
        "已停止本机控制，正在断开。" => "Control stopped. Disconnecting…",
        "请先在本机核对未决操作。" => "Review pending actions on this PC first.",
        "已移除本机凭据" => "Local credentials removed",
        "收到窗口访问请求" => "Window access requested",
        "请在本机确认目标窗口和权限。" => "Confirm the target window and permissions on this PC.",
        "本次请求未获授权" => "Request denied",
        "未能切到获准的前台窗口，本次请求已拒绝。" => "Could not focus the approved window. Request denied.",
        "正在核对目标窗口和位置。" => "Checking the target window and its position.",
        "正在逐个请求最小化可见文件夹窗口" => "Minimizing visible folder windows one at a time",
        "正在逐个请求最小化本次选定的可见窗口" => "Minimizing selected visible windows one at a time",
        "正在逐个请求关闭可见文件夹窗口" => "Requesting to close visible folder windows one at a time",
        "正在逐个请求关闭本次选定的可见窗口" => "Requesting to close selected visible windows one at a time",
        "遇到确认提示将停止，不会代为确认。" => "Stops at any confirmation prompt and leaves it to you.",
        "正在共享所有显示器" => "Sharing all displays",
        "正在共享整个桌面，本机键鼠不会中断任务。" => "Sharing the entire desktop. Local input does not interrupt the task.",
        "允许一次应用切换或启动记事本" => "One app switch or Notepad launch allowed",
        "应用操作中，可从托盘停止并断开。" => "Controlling an app. Stop and disconnect from the system tray.",
        "共享桌面概览与当前目标窗口" => "Sharing desktop overview and target window",
        "本机分析全桌面，仅发送目标窗口" => "Analyzing the desktop locally. Sending only the target window.",
        "正在采集已授权窗口的实时画面" => "Capturing the approved window live",
        "已授权本次任务" => "Task approved",
        "正在共享所有显示器的概览。" => "Sharing an overview of all displays.",
        "桌面感知中，仅发送前台目标窗口。" => "Desktop awareness active. Only the foreground target window is sent.",
        "正在实时采集当前窗口。" => "Capturing the current window live.",
        "正在共享一个窗口。" => "Sharing one window.",
        "核对前台应用窗口" => "Checking the foreground window",
        "已暂停，可在任务页面改口、继续或停止任务。" => "Paused. Change your instructions, resume or stop on the task page.",
        "已继续，下一步需要重新读取窗口。" => "Resumed. The window will be checked again before the next step.",
        "已暂停操作" => "Paused",
        "已继续操作" => "Resumed",
        "窗口授权已结束" => "Window access ended",
        "本次控制已结束，管理连接保持在线。" => "Control ended. The management connection remains active.",
        "本次授权已结束。" => "Access ended.",
        "当前任务已停止，未能核实操作结果。不会重复执行，可发起新任务。" => "Task stopped. The result could not be verified. The action will not be repeated. You can start a new task.",
        "未能核实操作结果，请在本机核对，切勿重复提交。" => "Could not verify the result. Check it on this PC. Do not submit again.",
        "管理连接中断" => "Management connection lost",
        "已分享可用应用名称" => "Shared available app names",
        "不含窗口标题、路径和图像" => "Excludes window titles, paths and images",
        "已建立任务控制通道" => "Task control channel connected",
        "本次控制通道已中断" => "Task control channel interrupted",
        "请发起新任务，旧操作不会重试。" => "Start a new task. Previous actions will not be retried.",
        "任务控制通道已结束" => "Task control channel closed",
        "已发送桌面画面和控件信息" => "Desktop image and control details sent",
        "已发送窗口图像和控件信息" => "Window image and control details sent",
        "已发送控件信息" => "Control details sent",
        "已核实执行结果" => "Result verified",
        "已派发，结果未核实，不会重复执行" => "Sent. Result unverified. The action will not be repeated.",
        "未执行" => "Not executed",
        "结果未核实，本次任务已停止" => "Result unverified. Task stopped.",

        // Host command errors
        "请求无效，请核对输入。" => "Invalid request. Check your input.",
        "请先断开连接并等待操作结束。" => "Disconnect and wait for the current operation to finish.",
        "不支持的请求。" => "Unsupported request.",
        "请先在本机解锁 Windows 桌面。" => "Unlock the Windows desktop on this PC first.",
        "此电脑已有本机凭据，请先解除原配对。" => "This PC already has credentials. Unpair it first.",
        "请输入有效的电脑名称。" => "Enter a valid PC name.",
        "未找到可用的设备凭据。" => "No usable device credentials found.",
        "桌面访问初始化失败，请重新打开 AwesomeDive。" => "Could not initialize desktop access. Reopen AwesomeDive.",
        "此电脑没有已保存的凭据。" => "No credentials saved on this PC.",
        "请先核对未决操作。" => "Review pending actions first.",
        "没有待核对的操作。" => "No actions need review.",

        // Action names are labels only. The underlying capability IDs are never translated.
        "读取可见控件" => "Read visible controls",
        "获取窗口图像" => "Capture the window",
        "触发控件" => "Activate a control",
        "勾选复选框" => "Check a box",
        "取消勾选" => "Uncheck a box",
        "选择单项" => "Select an item",
        "聚焦编辑框" => "Focus a text field",
        "按图定位控件" => "Locate controls by image",
        "填写文本" => "Set text",
        "滚动列表" => "Scroll a list",
        "点击控件" => "Click a control",
        "双击控件" => "Double-click a control",
        "控件内右击" => "Right-click within a control",
        "指向控件" => "Point at a control",
        "控件内拖动" => "Drag within a control",
        "填写文本框" => "Fill a text field",
        "在插入点或选区输入" => "Type at the cursor or selection",
        "滚动指定控件" => "Scroll a control",
        "编辑框内按键" => "Press a key in a text field",
        "编辑框内组合键" => "Use a shortcut in a text field",
        "未知权限" => "Unknown permission",
        "已派发 · dispatched" => "Dispatched",
        "结果未知 · unknown" => "Result unknown",

        // Local badge, shared overlay and history
        "AwesomeDive · 本机" => "AwesomeDive · Local",
        "等待你确认" => "Awaiting confirmation",
        "正在听" => "Listening",
        "思考中" => "Thinking",
        "播报中" or "正在播报" => "Speaking",
        "操作中" => "Controlling",
        "已暂停" => "Paused",
        "待命" => "Ready",
        "正在识别" => "Transcribing",
        "已静音" => "Muted",
        "处理中" => "Working",
        "只读中" => "Viewing",
        "收起主窗口" => "Hide main window",
        "展开主窗口" => "Show main window",
        "关闭麦克风" => "Mute microphone",
        "开启麦克风" => "Unmute microphone",
        "清除屏幕标记" => "Clear screen annotations",
        "退出本机 Dive" => "Exit local Dive",
        "急停 Ctrl+Alt+F10" => "Stop Ctrl+Alt+F10",
        "托盘可断开" => "Disconnect from tray",
        "屏幕共享中" => "Sharing screen",
        "收起历史" => "Hide history",
        "查看历史" => "History",
        "本次 Dive 对话历史" => "History for this Dive session",
        "对话历史" => "Chat history",
        "收起" => "Hide",
        "收起对话历史" => "Hide chat history",
        "仅本次 Dive 可见，退出或锁屏后清空。" => "Cleared when you exit Dive or lock your screen.",
        "部分消息未能完整显示，请在主界面查看。" => "Some messages are incomplete. View them in the main window.",
        "本次对话" => "Current conversation",
        "你" => "You",
        "Ctrl + Alt + F10  急停" => "Ctrl + Alt + F10  Stop",
        "全桌面感知 · 可控" => "Desktop · Control",
        "全桌面感知 · 只读" => "Desktop · View only",
        "实时共享并控制" => "Live control",
        "实时只读共享" => "Live view only",
        "应用操作中" => "App control",
        "正在控制" => "Controlling",
        "正在只读共享" => "View only",
        "在任务页面改口或继续" => "Edit or resume on task page",
        "共享所有显示器概览" => "Sharing all displays",
        "只共享目标窗口" => "Sharing target window only",
        "本机键鼠不中断任务" => "Local input won't stop the task",

        // Pairing and confirmation dialogs
        "拒绝" => "Deny",
        "取消" => "Cancel",
        "确认配对的账号与设备" => "Verify account and device",
        "确认配对" => "Confirm pairing",
        "请独立核对网关地址和服务器指纹，并确认账号、别名和设备指纹一致。配对仅登记设备。请在配对完成后连接电脑。" => "Independently verify the gateway address and server fingerprint. Check the account, device name and device fingerprint. Pairing only registers the device. Connect this PC after pairing.",
        "核对待确认的操作" => "Review pending action",
        "下一步" => "Next",
        "先检查原应用中的实际记录。若操作未生效或结果仍然不明，请拒绝确认并保留当前状态。" => "Check the result in the original app. If the action had no effect or the result is unclear, deny confirmation and leave the action pending.",
        "我已核对应用，确认这个动作已生效，并同意继续。" => "I checked the app, verified the result and agree to continue.",
        "允许这次窗口访问吗？" => "Allow window access?",
        "仅允许本次任务" => "Allow for this task only",
        "窗口内容会发给配对服务器和指定模型。无法识别模型接收方时请拒绝。只勾选已核实的低风险控件。" => "Window content will be sent to the paired server and selected model. Deny access if you cannot identify the recipient. Select only verified, low-risk controls.",
        "在本机选择窗口…" => "Choose a window on this PC…",
        "点击后在本机列出可用窗口。批准前不会向网关发送控件信息或图像。" => "Click to list local windows. No control details or images are sent to the gateway before approval.",
        "我已检查该窗口，允许按需上传客户区图像" => "I checked this window and allow images of its content area to be uploaded as needed.",
        "请同时勾选需要填写的正文或单元格。" => "Also select the text or cells to fill in.",
        "本次将允许 " => "Allow for this task: ",
        "正在核对本机控件，只在此处显示…" => "Checking local controls. Results are shown only here…",
        "请选择当前标签对应的本机 UTF-8 文本文件，用于核对原文和保存结果。" => "Select the local UTF-8 file for the current tab to check the original text and saved result.",
        "核对记事本当前标签 · 选择同一份本机 UTF-8 文件" => "Verify the current Notepad tab · Select the same local UTF-8 file",
        "文本文档 (*.txt)|*.txt" => "Text documents (*.txt)|*.txt",
        "未选择核验文件，请重新选择窗口。" => "No verification file selected. Choose the window again.",
        "本次只读。" => "View only for this task.",
        "此窗口没有可授权的操作控件，请更换窗口或拒绝。" => "No controls are available for approval. Choose another window or deny access.",
        "填写会替换当前标签的全部正文。勾选保存将写回原文件。请核对当前标签和文件路径。\n" => "Entering text replaces all text in this tab. Selecting Save writes to the original file. Check the tab and file path.\n",
        "在当前工作表中逐格替换内容。仅列出 A1:D8 中可编辑的可见单元格。勾选保存将写回整个工作簿。" => "Replaces cells individually on this sheet. Only visible, editable cells in A1:D8 are listed. Selecting Save writes the entire workbook.",
        "至少勾选一个需要操作的控件。未勾选的控件不能操作。" => "Select at least one control. Unchecked controls cannot be operated.",
        " 检测到敏感或无法确认的区域，此窗口禁止截图。" => " Sensitive or unverified areas detected. This window cannot be captured.",
        " 按图定位仅限勾选的按钮，需另行允许图像。" => " Image targeting is limited to selected buttons and requires separate image access.",
        "无法核对已保存的本地 UTF-8 文档，请检查当前标签和所选文件是否一致。" => "Cannot verify the saved local UTF-8 file. Check that it matches the current tab.",
        "请选择已保存、可写、单独打开的本机 .xlsx 工作簿。暂不支持保护、宏或多窗格。" => "Choose a saved, writable local .xlsx workbook opened on its own. Protected sheets, macros and multiple panes are unsupported.",
        "无法确认窗口状态，请更换窗口或拒绝。" => "Cannot verify window state. Choose another window or deny access.",
        "点击允许后有 2 秒准备时间。请保持目标窗口在前台。本机键鼠不会停止控制，需要停止时请从托盘断开。" => "You have 2 seconds after approval. Keep the target window in front. Local input does not stop control. Disconnect from the system tray to stop.",
        "保存工作簿" => "Save workbook",
        "记事本正文" => "Notepad text",
        "保存文本文件" => "Save text file",
        "确认已人工核对" => "Confirm manual review",
        "请仅在本机确认这个动作已生效后选择“确认已生效”。配对服务器会在下次查询时收到核对结果。此操作不会重发指令，也不会自动恢复授权。" => "Choose Confirm result only after checking the action on this PC. The paired server will receive the review on its next query. The command will not be resent or access restored automatically.",
        "确认已生效" => "Confirm result",
        "移除本机私钥后需要重新配对。请同时在服务器上撤销这台设备。继续吗？" => "Removing the local private key requires pairing again. Revoke the device on the server as well. Continue?",
        "移除凭据" => "Remove credentials",

        // Native panel and tray
        "此会话已运行 AwesomeDive。请从托盘打开。" => "AwesomeDive is already running. Open it from the system tray.",
        "无法打开客户端。请确认可使用当前 Windows 桌面。" => "Cannot open AwesomeDive. Check that this Windows desktop is available.",
        "打开 AwesomeDive" => "Open AwesomeDive",
        "立即停止并断开" => "Stop and disconnect now",
        "退出" => "Quit",
        "按 Ctrl + Alt + F10 立即停止并断开。" => "Press Ctrl + Alt + F10 to stop and disconnect immediately. ",
        "快捷键被占用，请右键托盘图标选择“立即停止并断开”。" => "Shortcut unavailable. Right-click the tray icon and choose Stop and disconnect now. ",
        "本机键鼠可与 Agent 同时使用。锁屏会停止当前控制。" => "You can use the keyboard and mouse alongside the agent. Locking the screen stops control.",
        "已登记的电脑" => "Paired PC",
        "连接到服务器" => "Connect to server",
        "连接" => "Connect",
        "本机已暂停后续写操作。请先点击“停止并断开”，再在原应用中核对结果。" => "Further changes are paused. Select Stop and disconnect, then check the result in the original app.",
        "请在原应用中核对结果。无法确认时保留待核对状态，切勿重复提交。" => "Check the result in the original app. If unsure, leave it pending. Do not submit again.",
        "连接此电脑" => "Connect this PC",
        "AwesomeDive · 正在共享一个窗口" => "AwesomeDive · Sharing a window",
        "AwesomeDive · 操作已暂停" => "AwesomeDive · Paused",
        "本机确认模式" => "Local approval",
        "设备网关地址（HTTPS）" => "Device gateway URL (HTTPS)",
        "服务器证书指纹（SHA-256）" => "Server certificate fingerprint (SHA-256)",
        "本机别名" => "PC name",
        "在服务器的设备登记页输入配对码，再核对下方设备指纹。" => "Enter the pairing code on the server’s device registration page, then check the device fingerprint below.",
        "停止并断开" => "Stop and disconnect",
        "移除本机凭据" => "Remove credentials",
        "待核对的操作" => "Actions to review",
        "动作 ID" => "Action ID",
        "确认此项结果" => "Confirm result",
        "如何停止共享" => "How to stop sharing",
        "连接后，每次任务都要在本机选择一个窗口。只批准可信的低风险应用。不要授权含密码、个人信息或机密资料的窗口。最小化可收起到系统托盘。" => "Choose a local window for each task after connecting. Approve only trusted, low-risk apps. Never allow windows containing passwords, personal information or confidential data. Minimize to hide in the system tray.",
        _ => text
    };
}
