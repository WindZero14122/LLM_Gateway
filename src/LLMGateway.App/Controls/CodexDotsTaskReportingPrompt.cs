namespace LLMGateway.App.Controls;

internal static class CodexDotsTaskReportingPrompt
{
    internal const string Text = """
        请把我交给你和你派给子代理的任务主动登记到 LLM Gateway 浮动侧栏的「任务」页。只在 Gateway 桌面已运行、同一 Windows 用户已开启本机进度上报时尝试；HTTP 网关服务不必启动。上报不可用或被拒绝就继续工作，不要启动应用、改设置、开网络或阻塞任务。

        协调者用临时随机 UUID 生成 Reporter 和每项任务的 Id，派单时提交 Start。标签用简短任务名，不放路径、命令、聊天、结果或密钥。阶段变化时提交 Update，阶段只写 Working、Checking 或 Blocked；成功、失败、取消都要 Finish。

        确实指定且知道精确模型 ID 时，在 Start 填 RequestedModelId（不是显示名称），不要同时填 RequestedModel。确实继承时省略 RequestedModelId，填 RequestedModel 为 Inherited。不确定则省略。思考档位只按实际派单填 RequestedEffort；确实继承填 Inherited，未知则省略。不要猜测实际运行的模型或档位。模型名称只来自网关已加载且仍属于当前 OpenAI OAuth 账号的目录，无需导入模型；没有已加载的目录时，符合格式的 GPT 版本 ID 会注明「未核对目录」。上报不会刷新目录。若旧版网关不支持 RequestedModelId，省略该字段，不改设置。

        从已安装的 LLMGateway.exe 同目录调用 lg-progress.exe submit，仅通过私有重定向的 UTF-8 标准输入发送一个 JSON 对象后关闭 stdin。不要把 UUID、能力凭证或 JSON 放进命令行参数、日志、聊天或文件。随任务复用 Reporter 和 Id，每次有效更新递增 Sequence。下面是字段示例：UUID 占位符换成临时随机 UUID；仅在实际派单指定时填真实的 <model-id> 和 <effort>，否则按上面的规则省略或标记继承。

        {"Reporter":"<reporter>","Command":{"Action":"Start","Id":"<id>","Sequence":1,"Category":"Other","Role":"Coordinator","Stage":"Working","Label":"核对本次改动","RequestedModelId":"<model-id>","RequestedEffort":"<effort>"}}
        {"Reporter":"<reporter>","Command":{"Action":"Update","Id":"<id>","Sequence":2,"Stage":"Checking"}}
        {"Reporter":"<reporter>","Command":{"Action":"Finish","Id":"<id>","Sequence":3}}

        只有同一 Reporter 有活着的父任务、能私下交接且有私有 stdin 时，才在子任务的 Start 额外填 ParentId 和新生成的 ChildCloseCapability。子代理只拿自己的 Id 和能力凭证，不拿 Reporter；完成时可只发送下列 JSON，且只能关闭自己的标记。没有安全通道、凭证过期或关闭失败时，由协调者收尾。
        {"ChildFinish":{"Id":"<child-id>","Capability":"<child-capability>"}}
        """;
}
