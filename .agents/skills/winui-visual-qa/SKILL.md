---
name: winui-visual-qa
description: Review and improve LLM Gateway WinUI 3 interface changes using matched screenshots from the real Windows app and re-test the changed interaction before delivery.
---

# LLM Gateway WinUI 视觉验收

用于有用户可见变化的阶段性更新。纯后端改动不需要走这个流程。功能跑通是内部初稿，不是视觉交付。

## 1. 采集可比较的证据

- 锁定基线和候选的提交 SHA。优先在 GitHub Actions 的 Windows 运行器上启动真实 WinUI 应用，不改用户安装版本。复用仓库中已验证的截图流程；查阅[外置侧栏实拍试点](https://github.com/WindZero14122/LLM_Gateway/actions/runs/48055009957)及[微软的 WinUI 测试 Skill](https://github.com/microsoft/winappCli/blob/main/plugins/winui/agent-plugin/skills/winui-ui-testing/SKILL.md)。若不存在可复用的流程，可在授权的 Windows 测试环境中实拍；没有真实 Windows 渲染证据就标记待验，不用网页或效果图替代。
- 在同一窗口大小、主题、DPI、语言、测试配置及界面状态下拍摄前后 PNG。只捕获目标应用窗口，用独立配置目录、合成数据和独立端口；不把真实日志、账号、密钥或第三方窗口带进截图。
- 至少覆盖改动入口的正常、窄窗口尺寸及打开后状态。按风险增加导航展开与收起、长中文标签、空/载入/错误状态、深色、高对比、125% 或更高缩放。只承诺实际执行的矩阵。记录像素尺寸、缩放、主题、提交、证据路径及实做的交互；拒绝空白、裁错窗口或明显未渲染的证据。

## 2. 评审并修正

- 用 Gemini 的任务模式和 Neon 看实际的前后图，按可发现性、图标/文案含义、主次层级、对齐/间距、裁切、滚动和焦点状态给出问题。区分图中观察到的事实、推测和必须操作才能验证的项目。
- 请 Gemini 在授权的功能分支或独立候选分支直接改。无写权限或不能执行时，让她给出明确的文件、符号、可应用的补丁或替换步骤以及复验条件，由 Dot 审核、实现。不能联系 Gemini 时不把其他检查标作 Gemini 评审。
- 只修观察到的问题。保留已确认的入口位置、功能、存储行为、自动化 ID 和可访问名称，除非这些本身就是需求。不要为统一观感改写无关页面或行为。

## 3. 改后复验再交付

- 重建候选版本，用相同条件重拍并逐张查看；操作实际入口，校验目标页、对话框或独立窗口真的打开。检查可见标签无截断、预期次序不变、窄窗口布局正常；按风险实测 Tab/Shift+Tab、焦点环、Enter/Space、退出与焦点恢复。
- 把编译、单元测试、UI Automation、目视比较、键盘和真实读屏分开记录。UIA 的 Name/AutomationId 不等于 Narrator 已朗读；单一尺寸或浅色主题的截图不等于全矩阵通过。
- 交付时提供候选提交与截图链接，列出修复、操作结果、未覆盖项。需要的视觉证据缺失时只报告进度，不写成已验收。不因此获得合并、发布、安装或访问用户电脑的授权。
