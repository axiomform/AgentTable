# Agentable 开发约定

本仓库实现 .NET 10 配表工具。先读 README.md 和 docs/v1.md。工作目录和 CLI 当前目录是两个独立概念。

## 边界

- XML 是唯一结构来源。一张表由同目录的 Name.table.xml 和 Name.xlsx 组成。按工作目录递归发现，禁止引入手工注册表。
- Data 工作表仅含字段名和标量数据。保留原始行列定位，禁止猜测列名、删除数据、静默转型或执行单元格公式。
- 迁移逐项显式指定。先预览，写入前检查文件冲突，保存备份。生成和校验只读源文件。
- Generator 只消费已校验的表。通过内嵌 Scriban 模板生成 .proto，独立输出 ProtoJSON。禁止在产品代码中调用 protoc 或生成 C#。首版不实现 MCP、迁移表达式和嵌套字段。
- CLI 负责参数和结果展示。业务规则放入 Core 和 Application，文件细节留在 IO。新增依赖在 Directory.Packages.props 集中管理。

## 验证

- 在仓库根目录运行 `dotnet build Agentable.slnx -c Release` 和 `dotnet test Agentable.slnx -c Release`。
- 修改模板或 JSON 时，检查 tests/Agentable.Tests 中的协议样例和 Google.Protobuf 往返测试。测试可使用 protoc。
- 修改写入或迁移时，用临时目录覆盖预览、失败不写入、保留原值和显式操作的场景。不要在用户配表上做破坏性测试。
- 保持文档命令与实际 CLI 同步。不要提交构建缓存、备份或测试输出。遵循现有 .agents/skills/git/SKILL.md 的 Git 约定。
