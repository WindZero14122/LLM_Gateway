## 变更摘要
简要说明本次 PR 解决的问题或新增的能力。

## 改动范围
- [ ] `LLMGateway.Core`
- [ ] `LLMGateway.Infrastructure`
- [ ] `LLMGateway.Providers`
- [ ] `LLMGateway.Server`
- [ ] `LLMGateway.App`
- [ ] 文档 / 脚本 / 测试

## 验证情况
请如实勾选或补充已执行的检查：
- [ ] `dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false`
- [ ] `dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1`
- [ ] `pwsh -File eng/Validate-Project.ps1`
- [ ] 对应模块 Smoke / 手工端到端验收（说明具体环境）

## 安全与边界自检
- [ ] 未包含真实密钥、Token、数据库或用户运行数据
- [ ] 未引入隐式 Failover 或破坏现有认证/来源分区
- [ ] 若涉及表结构变更，已通过 EF Core Migrations 演进
