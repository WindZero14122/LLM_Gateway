# 灵感评审 Markdown 查看器

日期：2026-09-30。范围：仅评审正文展示，不执行样例中引用的开发指令，不更改评审生成、存储、优先级、请求账本或模型服务。

## 格式判断

样例外层是 JSON 风格包装，正文采用 Markdown：`**加粗**`、反引号行内代码、编号列表和空行分段。`【可行性】`等不是标准 Markdown 标题，但属于现有评审模板的分节约定，可在展示层提升为标题。查看器接收仓储已提取的 `ReviewResultText`，不解析外层 JSON，不修复样例里未转义的双引号。

## 一手来源与决定

- [Markdig 官方仓库](https://github.com/xoofx/markdig)：CommonMark 解析器，提供 AST 和禁用 HTML 的 pipeline；采用 AST 转 WinUI 文档对象，不生成 HTML。
- [Markdig 1.4.0 官方版本](https://github.com/xoofx/markdig/releases/tag/1.4.0)及 [NuGet 官方包](https://www.nuget.org/packages/Markdig/1.4.0)：固定项目依赖 1.4.0，支持 .NET 10；无需安装另一个桌面程序。
- [Microsoft RichTextBlock 指南](https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/rich-text-block)：原生段落、格式化 inline 和文本选择；现有 WinUI 页面接入 RichTextBlock，不引入 WebView。
- [Microsoft Paragraph API](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.documents.paragraph?view=windows-app-sdk-2.0)：使用段落 Margin、字体和排版属性呈现章节、列表、引用和代码。
- [Markdig BSD-2-Clause 许可](https://github.com/xoofx/markdig/blob/1.4.0/license.txt)：将版权和许可随 App 的 `ThirdPartyNotices/Markdig-LICENSE.txt` 一起发布。

网页搜索技能指定的专用搜索服务在本会话不可用，使用现有网页工具检索上述官方资料。不使用二手文章代替官方资料。

## 支持与安全边界

- 支持段落、标题、粗体/斜体/删除线、行内代码、编号/项目/嵌套列表、引用、围栏与缩进代码、分隔线和显式 HTTP(S) 链接。
- 原文不变；选中文字复制为可读文本，右键“复制评审原文”复制含 Markdown 的完整原文。
- 不执行 HTML、脚本或 XAML，不自动下载图片，不创建 WebView。图片只显示 alt。file/data/javascript 等链接不成为可点击链接；带用户信息或控制字符的 URL 也拒绝。
- 超过 64K 字符、过深结构回退完整纯文本，不截断内容；未知块保留原文。不宣称支持 GFM 表格、公式或任意 HTML 布局。
- 未评审、失败状态保留原文案、灰化及按钮锁定规则，无数据库迁移。

## 验证

最终测试、构建、安装器和原生 UI 验收记录见 `HANDOFF.md`。独立窗口链接生产解析器及 renderer，以用户样例验证宽/窄窗口、滚动和原文复制，不运行生产网关或访问用户数据库；这不等同于安装后真实侧边栏页面点击验收。
