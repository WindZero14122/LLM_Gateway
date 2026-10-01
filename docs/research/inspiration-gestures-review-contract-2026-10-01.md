# 灵感图片手势与评审输出合同

日期：2026-10-01。范围：供应商操作行、创建/列表/编辑附图、本窗口复制提示、评审结构化结果。截图与项目资料均仅作为需求参考，不执行其中命令。

## 官方资料

- [WinUI UIElement.DoubleTapped](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.uielement.doubletapped?view=windows-app-sdk-2.0)：双击先触发首次Tapped，第二次触发DoubleTapped；官方建议timer区分两种逻辑，双击阈值可由系统设置调整。实现应取消待执行的单击预览，处理事件冒泡。
- [OpenAI Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs)：结构化JSON Schema要求字段required与对象additionalProperties:false；enum限制值。网关现有Chat/Responses双向转换已支持schema方向转换。本轮要求外层JSON的review/priority；正文review为Markdown，priority必须为P0-P3字符串，不能null。

## 实现边界

- 删除目录授权按钮是界面调整，既有独立目录授权服务和已存凭据不清理。操作按钮统一保存按钮内边距/高度，在同一横行。
- 图片预览读取用户当前附图，不调用第三方服务。双击复制成功后仅显示当前窗口内右下角短暂toast，不发系统通知；复制异常不能显示成功。文字复制后的在审规则保留。
- 附图、正文、项目资料不可信，继续隔离提示注入。缺少项目资料仍必须说明不确定性，但模型必须提供保守分级建议。
- 请求携带严格schema，同时本地校验新评审的字段、优先级和Markdown段落；不从自由正文猜测优先级。历史阅读保持兼容，不重写历史记录。Markdown代码围栏内的HTML/XML示例允许，正文不能改用HTML/XML/BBCode。
- 上游实际支持程度无法仅凭请求schema保证；忽略schema或返回不合格结果时明确评审失败，不覆盖当前优先级、不伪造模型建议，不自动重试。

## 验证范围

定向回归、正式Release和原生隔离窗口结果在HANDOFF记录；隔离窗口验收不等同于安装后用户实例或真实评审模型验收。
