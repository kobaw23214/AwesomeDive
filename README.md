<p align="center">
  <strong>English</strong> · <a href="README.zh-CN.md">简体中文</a>
</p>

[![AwesomeDive — a voice-first desktop agent for Windows. Give a task, ask a question, change course.](docs/images/preview-en.png)](docs/images/task-en.png)

<p align="center">
  <a href="https://github.com/kobaw23214/AwesomeDive/releases/latest"><strong>Download for Windows 11 x64</strong></a>
  &nbsp; · &nbsp; <a href="#demo">Watch demo · 40s</a>
  &nbsp; · &nbsp; <a href="#first-run">First run</a>
  &nbsp; · &nbsp; <a href="docs/BUILD.md">Build from source</a>
  &nbsp; · &nbsp; <a href="https://github.com/kobaw23214/pogo">Pogo</a>
</p>

**AwesomeDive** is a Windows desktop agent you can talk to while it works. Ask it to use a visible control, interrupt to check a detail, then change the instruction. It keeps the task in the conversation and checks the screen again before acting.

Use your own OpenAI-compatible vision model on one PC, or pair the client with a self-hosted [Pogo](https://github.com/kobaw23214/pogo) workspace. A Pogo account is optional.

<a id="demo"></a>

## From three photos to an email draft

“Wait, did you keep the originals?” Watch the assistant check Downloads, attach the ZIP and save the email without sending it.

**macOS concept animation** with simulated files and email. The released client runs on **Windows 11 x64**.

https://github.com/user-attachments/assets/d4a90f2f-e5a7-47a7-b3bf-8339c8baa926

[Download the English version · 1080p MP4](https://github.com/kobaw23214/AwesomeDive/releases/download/v0.41.0/AwesomeDive-macOS-concept-en.mp4)

## Try changing your mind

> **You** · Export this image as a PNG at 2×.  
> **You** · Wait, how big would that be?  
> **AwesomeDive** · The original is 1200 × 800 px. At 2×, the PNG would be 2400 × 1600 px.  
> **You** · Make it 1.5× instead. Keep the PNG format.

In **Confirm steps**, you can inspect the proposed 1.5× selection and approve just that step. A visible, verified change can finish quietly. Open the action record to see what happened. If the target is unclear or an action fails, the agent can ask for help or report the problem.

[![Changing an export setting during a task, with an approval for the revised scale](docs/images/task-en.png)](docs/images/task-en.png)

*Actual client UI with an example conversation and simulated events.* [See the action record](docs/images/receipt-en.png) · [View model settings](docs/images/model-en.png)

## First run

1. **Install.** Download [the Windows ZIP](https://github.com/kobaw23214/AwesomeDive/releases/latest) and compare its SHA-256 with `SHA256SUMS`. Quit any older client. Extract the whole archive, review `Install.ps1`, then run `.\Install.ps1` from the extracted directory in Windows PowerShell. The app requests administrator permission when launched.
2. **Switch to English.** Open **设置 → 界面语言 → English**. This setting is saved on the PC.
3. **Connect a model.** Go to **Local Dive → Model settings**. Enter the API base URL, chat model ID and API key. If the chat model cannot take images, enter a separate vision model ID on the same endpoint. Windows encrypts the saved key for your account.
4. **Start small.** Choose **Text only** to leave the mic and speech playback off. Select **Guide only**, open a test window and ask *“Where can I change the export size?”* For a voice session, choose **Start local session**. This turns on the mic and folds the window into a floating icon.

**Stop desktop control with Ctrl + Alt + F10.** Check that the shortcut is available before you start. You can also stop from the tray.

## Choose what the agent can do

| Local mode | Sees the screen | Can operate the desktop |
| --- | --- | --- |
| Chat only | No | No |
| Guide only | Yes | No |
| Confirm steps | Yes | After approval for each step |
| Auto | Yes | Within the task and applicable checks |

**Text only controls audio.** To avoid screen capture, select **Chat only**. Screen-aware modes may send the entire desktop, including notifications, elevated windows and text on screen, to the model you configure. Marking an area does not crop the screenshot. Hide private material first. Use a test window for your first task.

## Voice and models

Speech recognition runs on the PC. Model requests go to your chosen endpoint. You can use a compatible local service on loopback or an HTTPS provider. Model capabilities, costs and speed depend on that service.

For spoken answers, configure a compatible speech API or choose **Local voices → Download and use**. The optional Qwen3-TTS pack takes about 2.31 GB to download. Allow 7 GB free during setup. The speech API receives the text to read aloud, which can contain details from the screen.

[![Local Dive with a configured model and the optional voice pack installed](docs/images/home-en.png)](docs/images/home-en.png)

## Connect to Pogo

End the local session and open **Server connection**. Pair using the gateway address and certificate fingerprint shown in [Pogo computer management](https://github.com/kobaw23214/pogo/blob/main/connect/README.md). Check the account on the PC before allowing access. The paired account can preview the desktop and request actions while connected. Stop and disconnect from the tray when finished.

## For developers

The [Rust engine](engine/) coordinates conversation, execution and verification. [Tauri 2](host/) hosts the [Leptos UI](ui/). The [Windows worker](windows-client/) combines UI Automation with [native capture](connect/native-desktop/). The [speech renderer](voice/) runs in its own process.

[Build and test](docs/BUILD.md) · [Report a reproducible issue](https://github.com/kobaw23214/AwesomeDive/issues/new/choose) · [Apache-2.0](LICENSE) · [Third-party notices](installer/THIRD-PARTY-NOTICES.txt) · [Speech model licenses](scripts/dive-asr-NOTICE.txt)

When reporting a bug, include the app version, Windows build, language, control mode and a minimal example. Remove keys, pairing codes, private screen content and account details.
