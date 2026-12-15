# 本地剪辑 MCP：让 Agent 操作 LLM Gateway 媒体工作区

剪辑工具通过 [MCP stdio](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) 运行。客户端在同一台电脑启动一个进程，并由启动参数绑定一个项目。它不是公开 HTTP 服务。Windows 桌面安装包自 1.8.4 起包含两个 Python 脚本，不包含 Python、FFmpeg 或 ffprobe。使用 Python 3.10+、FFmpeg 和 ffprobe；预览/导出需 FFmpeg 支持 libx264、AAC 和 mov_text。

## 连接客户端

Windows：打开「连接 → MCP → 视频剪辑 MCP」。选择专用素材目录，复制 Codex TOML 或通用 MCP JSON。网关检查 PATH 中的工具，也可以手选包含 FFmpeg 和 ffprobe 的文件夹。两者来自同一个 [Windows FFmpeg 下载包](https://ffmpeg.org/download.html)。缺少 Python 时请安装 [Python Windows 版](https://www.python.org/downloads/windows/)并加入 PATH。检查只查找文件，不会下载、运行或修改客户端。剪辑配置不含密钥，转写仍需另行配置和授权。

在支持本地 stdio 的客户端里添加如下启动配置（这是常见 JSON 格式；配置入口以客户端为准）：

```json
{
  "mcpServers": {
    "llm-gateway-media": {
      "command": "py",
      "args": ["-3", "C:/repo/LLM_Gateway/tools/media-workspace/media_workspace_mcp.py",
               "--project", "D:/edits/interview"]
    }
  }
}
```

Linux/macOS 用 `python3` 并删掉 `-3`。在这个示例里，启动进程会初始化 `D:/edits/interview`，Agent 只能通过工具按文件名导入该项目下 `inbox/` 内的素材。操作者先把原片、旁白音频和补镜头保存到这里。不要把其他项目、整个用户目录或不受信任进程能写入的目录用作工作区。

## 工具与工作流

1. 用 `media_import` 导入 inbox 里的文件名，或用 `media_list_assets` 找已导入的素材。工具不收任意操作系统路径、URL、Shell 命令或 FFmpeg 自定义参数。
2. 可选：用户同意上传该素材的音频后，用 `media_transcribe` 得到源时间轴的词级时间戳。下面说明如何启用。Agent 依照选中的句子编排剪辑并换算字幕时间，不把整段源字幕不加调整地塞回成片。
3. 用 `media_save_timeline` 保存裁切、拼接、字幕和一条可选旁白，用 `media_read_timeline` 核对内容。格式与[本地剪辑 CLI](local-media-workspace.md)一致。比如保留原片的 0–2 秒与 3–6 秒，原片 3.5 秒的词应从成片 2.5 秒起显示。
4. 先用 `media_preview` 做 360p 预览，审阅后用 `media_export` 做 720p 导出。两者返回项目内 `outputs/` 的相对文件路径，不覆盖以前的成片。渲染工具串行执行，素材较长时请在 MCP 客户端留足工具调用时间。

可以把此前通过[配音](bailian-token-plan-speech.md)或[视频生成](bailian-token-plan-video.md)接口生成的文件下载到 inbox。同样支持已经拥有的本地素材；此 MCP 不自动访问签名链接、启动 TTS/视频生成或下载文件。

### 启用转写

在启动客户端的环境注入 `LLMGATEWAY_LOCAL_API_KEY`（**本地网关** Key，不是百炼 Key）及 `LLMGATEWAY_BAILIAN_ASR_PROVIDER_ID`（已启用的 Token Plan 实例 ID）。不要把 Key 写进配置样例、仓库或交给模型。网关端口默认 8317，不同时在启动参数指定 `--gateway-port`。两项环境变量都不设置时，MCP 不会列出转写工具。

每次转写要求显式传入 `allow_cloud_processing: true`。工具进行本地音频抽取，把最长 5 分钟的音频发到同一台电脑的 `127.0.0.1` 网关转写端点；网关再按自己的 Token Plan 配置发给百炼。不会跟随重定向，不给 FFmpeg 子进程传递网关密钥，也不将原始网关错误正文写入 MCP 日志。字幕和其它本地剪辑操作不走云端。

## 验收边界

在真实 FFmpeg 上运行 `python3 -m unittest discover -s tools/media-workspace -v`。端到端用例用合成采访、旁白和补镜头，使用模拟本地 ASR 响应，按返回时间戳删除一句并重排字幕，再通过 MCP 输出可验证的预览和视频。**自动化未使用真实百炼账号或真人采访。** 真实环境首次验收，请用获准上传的短录音，人工确认字幕对齐、旁白音量和 MP4 可播放，再处理长素材。
