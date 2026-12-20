<p align="center">
  <a href="README.md">English</a> · <strong>简体中文</strong>
</p>

[![AwesomeDive，Windows 语音桌面助手。交代任务后，中途可以插问，也可以改主意。](docs/images/preview-zh.png)](docs/images/task-zh.png)

<p align="center">
  <a href="https://github.com/kobaw23214/AwesomeDive/releases/latest"><strong>下载 Windows 11 x64 版</strong></a>
  &nbsp; · &nbsp; <a href="#demo">观看演示 · 40 秒</a>
  &nbsp; · &nbsp; <a href="#第一次使用">第一次使用</a>
  &nbsp; · &nbsp; <a href="docs/BUILD.md">源码构建</a>
  &nbsp; · &nbsp; <a href="https://github.com/kobaw23214/pogo">Pogo</a>
</p>

**AwesomeDive** 是一款能边操作、边听你说话的 Windows 桌面助手。你可以让它看屏幕、找控件、连续执行多步操作。中途问一句，再补充位置或改口，它会结合当前任务理解你的意思，动手前重新核对画面。

一台电脑就能用。接入自己的 OpenAI 兼容视觉模型即可独立运行，也能连接自托管的 [Pogo](https://github.com/kobaw23214/pogo)。

<a id="demo"></a>

## 从三张产品图到一封邮件草稿

“等一下，原图还在吗？” 助手回到下载目录，核对三张原图，再把压缩包拖进邮件，按要求存为草稿。

**macOS 概念动画**，使用模拟文件和邮件。当前发布的客户端适用于 **Windows 11 x64**。

https://github.com/user-attachments/assets/5a66f1ee-b720-47e1-a12e-35098d47ba2c

[下载中文高清版 · 1080p MP4](https://github.com/kobaw23214/AwesomeDive/releases/download/v0.41.0/AwesomeDive-macOS-concept-zh.mp4)

## 中途改主意，接着做

> **你**　把这张图按两倍尺寸导出成 PNG。  
> **你**　等一下，放大后是多少像素？  
> **AwesomeDive**　原图是 1200 × 800 像素。按 2 倍导出，PNG 的尺寸是 2400 × 1600 像素。  
> **你**　改成 1.5 倍吧，格式还是 PNG。

开启「逐步确认」后，确认栏里显示的是你刚改的 **1.5 倍**。你可以只批准这一步。对于已经核实、结果一目了然的操作，助手可以静默完成，记录留在主窗口。目标不明确或遇到阻碍时，它会说明情况或请你选择。

[![调整导出比例，插问尺寸，再确认修改后的操作](docs/images/task-zh.png)](docs/images/task-zh.png)

*截图由真实客户端界面渲染，对话和操作事件使用示例数据。* [查看操作记录](docs/images/receipt-zh.png) · [查看模型设置](docs/images/model-zh.png)

## 第一次使用

1. **安装客户端。** 下载 [Windows 安装包](https://github.com/kobaw23214/AwesomeDive/releases/latest)，用同一发布页的 `SHA256SUMS` 核对文件。退出旧客户端，完整解压 ZIP。检查安装脚本后，在解压目录用 Windows PowerShell 运行 `.\Install.ps1`。应用启动时会请求管理员权限。
2. **配置模型。** 打开「本机 Dive → 模型设置」，填写模型接口地址、对话模型和 API Key。如果对话模型不支持图片，另填同一接口下的视觉模型。密钥由 Windows 按当前账户加密保存。
3. **先试一次只看不动。** 选择「仅文字启动」，再切换到「仅指导」。打开测试窗口，问它「在哪儿调整导出尺寸？」。想用语音时，点「启动本机会话」，麦克风会开启，主窗口收起为悬浮图标。
4. **切换语言。** 在「设置 → 界面语言」选择简体中文或 English，重新打开时保留选择。

**紧急停止桌面控制请按 Ctrl + Alt + F10。** 开始前确认快捷键可用，也可以从系统托盘停止。

## 你决定它能做什么

| 本机模式 | 能否读屏 | 能否操作桌面 |
| --- | --- | --- |
| 不读屏 | 否 | 否 |
| 仅指导 | 是 | 否 |
| 逐步确认 | 是 | 每一步经你批准后执行 |
| 自动操作 | 是 | 按任务要求执行，保留必要核验 |

「仅文字启动」关闭麦克风和播报。想避免截屏，请选「不读屏」。其他模式可能将整屏画面、通知、高权限窗口和可见文本发往你配置的模型。圈选区域不会裁切截图。请先移开私人内容，用测试窗口熟悉操作。

## 语音怎么工作

语音识别在电脑上完成。模型请求发到你设置的接口，可以使用本机回环地址上的兼容服务，或 HTTPS 云端服务。模型的效果、速度和费用取决于你选用的服务。

需要语音回答时，可设置兼容的语音 API，或在「本机音色」中点「下载并使用」。可选的 Qwen3-TTS 音色包下载量约 2.31 GB，安装时请预留 7 GB 空间。使用语音 API 时，服务会收到待朗读的文字，其中可能包含屏幕上的信息。

[![本机 Dive 主页，已配置模型并安装可选音色包](docs/images/home-zh.png)](docs/images/home-zh.png)

## 连接 Pogo

先结束本机会话，再打开「服务器连接」。根据 [Pogo 电脑管理](https://github.com/kobaw23214/pogo/blob/main/connect/README.md) 提供的网关地址和证书指纹配对。在电脑上核对账号后再允许连接。连接期间，配对账号可预览整个桌面并请求操作。使用完毕后，从托盘停止并断开。

## 参与开发

[Rust 引擎](engine/) 管理对话、执行和结果核验。[Tauri 2](host/) 承载 [Leptos 界面](ui/)。[Windows 执行器](windows-client/) 结合 UI Automation 与[原生画面采集](connect/native-desktop/)定位目标。[语音合成](voice/) 在独立进程运行。

[构建与测试](docs/BUILD.md) · [反馈问题](https://github.com/kobaw23214/AwesomeDive/issues/new/choose) · [Apache-2.0](LICENSE) · [第三方声明](installer/THIRD-PARTY-NOTICES.txt) · [语音模型许可](scripts/dive-asr-NOTICE.txt)

反馈时请附客户端版本、Windows 版本、界面语言、操作模式和最小复现步骤。请删去密钥、配对码、账号和私人画面。
