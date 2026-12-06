# LLM Gateway 本地剪辑工作区

这是第六阶段的本地工具，不启动 HTTP 服务，也不依赖百炼。先把原片或前几阶段生成的配音、视频保存为本地文件，再显式导入。需要 Python 3.10+ 和在 PATH 上的 FFmpeg、ffprobe；FFmpeg 需包含 libx264、AAC 和 mov_text。未捆进桌面安装包。下列为 Windows PowerShell 写法，Linux/macOS 将 `py -3` 换为 `python3`。

## 1. 初始化并导入

```powershell
py -3 tools/media-workspace/media_workspace.py --project .\my-edit init
py -3 tools/media-workspace/media_workspace.py --project .\my-edit import .\interview.mp4
py -3 tools/media-workspace/media_workspace.py --project .\my-edit import .\broll.mp4
py -3 tools/media-workspace/media_workspace.py --project .\my-edit import .\narration.wav
py -3 tools/media-workspace/media_workspace.py --project .\my-edit list-assets
```

导入按内容哈希去重并复制到项目下的 `assets/`，不改原件。支持 MP4、MOV、MKV、WebM、WAV、M4A、MP3；单文件最大 512 MiB / 30 分钟，视频宽高不超过 4096。只接收普通本地文件，不接 URL，不读取远程素材。请使用更新且信任的 FFmpeg，并将项目保存在私有目录。

## 2. 保存非破坏性时间线

把导入返回的 `asset_id` 填入 UTF-8 JSON 文件。例子用同一个原片删掉中间一段，再拼接另一段素材：

```json
{
  "version": 1,
  "clips": [
    {"asset_id": "<interview ID>", "start_ms": 0, "end_ms": 3000},
    {"asset_id": "<interview ID>", "start_ms": 5000, "end_ms": 8000},
    {"asset_id": "<broll ID>", "start_ms": 0, "end_ms": 2000}
  ],
  "captions": [
    {"start_ms": 0, "end_ms": 2800, "text": "采访开场"}
  ],
  "narration": {"asset_id": "<narration ID>", "start_ms": 6000}
}
```

`clips` 的时间是原素材内的起止毫秒，按列出的顺序拼接；字幕与旁白的时间基于拼好的时间线。支持最多 20 段、10 分钟、300 条有序不重叠的单行字幕、一条可选旁白。字幕可开关，不烧入画面。加旁白时原声统一降到 25%，旁白只保留总时长以内的部分。当前只支持顺序拼接，不支持转场、多层视频或多条旁白。

```powershell
py -3 tools/media-workspace/media_workspace.py --project .\my-edit set-timeline .\edit.json
```

保存前验证素材、边界和字段；失败不会覆盖之前的时间线。

## 3. 预览和导出

```powershell
py -3 tools/media-workspace/media_workspace.py --project .\my-edit preview
py -3 tools/media-workspace/media_workspace.py --project .\my-edit export
```

两者使用同一份时间线，输出 16:9、30 fps、H.264/AAC MP4；预览 360p，导出 720p。源画面按比例补边而不是拉伸，没声音的片段补静音。命令返回项目内的相对输出路径。项目原件、剪辑描述和既有输出均不被覆盖；失败会清理临时渲染文件。操作在本地执行，不对外发送素材。也可用[本地剪辑 MCP](local-media-mcp.md)让 Agent 操作同一工作区。

## 开发验收

```powershell
py -3 -m unittest discover -s tools/media-workspace -v
```

合成素材测试全链路，不读取个人素材：入库和去重、时间线的裁切/顺序、预览与导出尺寸、字幕的文字、旁白实际混音、短切片的逐帧误差。
