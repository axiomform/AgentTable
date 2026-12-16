# Agentable

用 XML 定义表结构，用 XLSX 编辑标量数据，通过同一套 .NET 库校验、迁移和生成。V1 的生成器只写 `.proto` 和 ProtoJSON。每张表各一份，两个目标目录分别指定。

[首版设计与文件规范](docs/v1.md) · [示例工作目录](examples/GameConfig) · [开发约定](AGENTS.md)

## 快速试用

需要 .NET 10 SDK。在仓库根目录使用 PowerShell 运行下面的命令。产品运行时无需安装 Excel 或 protoc。

```powershell
dotnet build Agentable.slnx -c Release
dotnet test Agentable.slnx -c Release --no-build

$cli = "./src/Agentable.Cli/bin/Release/net10.0/agentable.exe"
$work = "./examples/GameConfig"

& $cli -w $work schema list
& $cli -w $work row get Item --key 1001
& $cli -w $work validate
& $cli -w $work generate --proto-out ./artifacts/generated/proto --json-out ./artifacts/generated/data
```

示例包含两张表各三行。查看 `Item.proto` 中的 `optional int64 sell_price = 6`，对应 `Item.json` 的 `"sellPrice": "10"`。相对输出路径从进程当前目录解析。生成前全量校验，不修改源 XML 和 XLSX。

其他平台可使用 `dotnet run --project src/Agentable.Cli --` 加相同参数。也可以把命令安装到仓库内的工具目录。

```powershell
dotnet pack src/Agentable.Cli -c Release -o ./artifacts/packages
dotnet tool install agentable --tool-path ./artifacts/tools --source ./artifacts/packages --version 1.0.0
./artifacts/tools/agentable --help
```

## 从空工作目录开始

```powershell
$work = "./artifacts/MyConfig"
& $cli -w $work init
& $cli -w $work schema create Product --dir Shop --field id:int --field name:string --field price:long
& $cli -w $work xlsx create Product
& $cli -w $work row add Product --set id=1 --set name=药水 --set price=100
& $cli -w $work row update Product --key 1 --set price=120
& $cli -w $work row list Product --where price=120 --limit 10 --json
& $cli -w $work generate --proto-out ./artifacts/schema --json-out ./artifacts/data
```

`init` 创建目录并自动补齐工作目录的 `AGENTS.md`，已有内容保持不变。`schema create` 只写 XML，便于先补充约束和注释。`xlsx create --all` 可一次创建全部缺失的工作簿。

## 显式迁移示例

在上面创建的 `Shop/Product.table.xml` 里把 `price` 改为 `sell_price`，保留 `no="3"` 和 `type="long"`。再加入 `<field no="4" name="quality" type="int" min="1"/>`。

```powershell
& $cli -w $work xlsx diff Product
& $cli -w $work xlsx sync Product --rename price=sell_price --add quality --fill quality=1 --dry-run
& $cli -w $work xlsx sync Product --rename price=sell_price --add quality --fill quality=1
& $cli -w $work validate
& $cli -w $work row get Product --key 1
```

原来的价格仍为 120，新品质为 1。省略改名、少指定新增列或缺少必填值都会使本例失败。写入成功会返回原文件在 `.agentable/backups` 下的备份路径。详见[迁移规则](docs/v1.md#显式迁移)。

## 验证

`dotnet test` 使用临时工作目录和真实 XLSX 文件。测试项目借助 Grpc.Tools 编译独立的参考协议，核对模板输出，再用 Google.Protobuf 反序列化生成的数据。安装了 protoc 时，可以进一步执行 `pwsh -File ./scripts/verify.ps1` 验证仓库示例的实际产物。
