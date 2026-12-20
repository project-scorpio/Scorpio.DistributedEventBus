# 构建与发布

## 本地构建

要求 Windows PowerShell 或 PowerShell 7、.NET SDK `10.0.100`，以及能访问 NuGet 的工具还原网络。入口是根目录的 `build.ps1`，通过 `.config/dotnet-tools.json` 自动还原并调用 Cake 6.2.0。

```powershell
# 不自动打开覆盖率 HTML；适合本地和自动化
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 --openCoverage=false

# 本地想直接查看报告时可省略参数
.\build.ps1
```

默认流程：

1. 清理 `src`、`test` 的 bin/obj，以及 `artifacts/`、`TestResults/`、`.coverreports/`。
2. 逐个项目按当前配置编译两个源项目和两个测试项目；在 Windows 上预期 0 error、0 warning。
3. 逐测试项目执行 `dotnet test --no-build --framework net10.0 --settings ./coverlet.runsettings --collect "XPlat Code Coverage"`。
4. ReportGenerator 合并 OpenCover 原料，只保留 `Scorpio.DistributedEventBus` 和 `Scorpio.DistributedEventBus.RabbitMQ` 两个程序集，输出 HTML 到 `.coverreports/index.html`。
5. 如果环境存在 `SONAR_TOKEN`，执行 Scanner begin、测试、Scanner end；没有令牌时 Sonar 任务记录警告后回退为普通构建测试。

常用 Cake 参数示例：`--target=Build`、`--target=Test`、`--openCoverage=false`、`--configuration=Release`。参数由 `build.ps1` 原样传给 `build.cake`。

## 测试与覆盖率范围

测试不依赖真实 RabbitMQ。`RabbitMqConnectionFactoryAdapter` 和 `RabbitMqChannelAdapter` 仅封装 RabbitMQ.Client 对象，不参与覆盖率；测试通过内部抽象注入伪连接、伪 channel 和可编排失败的伪实现，覆盖核心总线与传输逻辑。

Sonar 项目键为 `project-scorpio_Scorpio.DistributedEventBus`，组织 `project-scorpio`，主机 `https://sonarcloud.io`。扫描只上报本仓库；排除 `bin/obj/artifacts/TestResults/.coverreports/tools`、构建脚本，并把 `TestResults/**/coverage.opencover.xml` 作为覆盖率输入。ReportGenerator 正向包含两个产品程序集，避免测试程序集或外部依赖进入 HTML 报告。

覆盖率与真实流水线结果见 [验证记录](verification.md)。

## 版本

根 `versions.props` 以 `ScorpioDistributedEventBus` 前缀管理版本，两个包共用版本。当前属性为 `0.1.0-preview.1`。构建/发布时可由 `build/version.cake` 生成日常构建或标签版本的 suffix，并传入 MSBuild 的 `ScorpioDistributedEventBusVersionSuffix` / `ScorpioDistributedEventBusVersionBuild`；发布前应核对 `dotnet pack` 的包版本及依赖范围。

## Package 与 Publish

- `Package` 目标只在 CI 且为发布分支/标签等条件时运行，执行 `dotnet pack`（含 `.snupkg` 符号包）到 `artifacts/`；没有产物会失败。
- `Publish` 目标只在 CI 发布条件满足时运行，需要 `NUGET_API_KEY`、`NUGET_SOURCE`、可选的 `NUGET_SYMBOL_SOURCE`。缺少密钥时明确失败而不是静默跳过。模板默认源是旧的 MyGet 地址；真实对外发布前应把 `NUGET_SOURCE` 指向目标 NuGet feed，并先对预览包做 `--skip-duplicate` 验证。
- PR 构建不会发布包；普通 main/dev push 产出测试和覆盖率 artifact。`NUGET_*` 是受保护密钥，不应打印到日志。

## GitHub Actions

`.github/workflows/ci.yml` 在 `main`、`dev` 的 push/PR、`v*` 标签和手动触发时运行，使用 `windows-latest` 与 SDK `10.0.100`，超时 45 分钟。流程 checkout（完整历史供 Sonar 使用）→ setup-dotnet → `./build.ps1` → upload-artifact@v7 上传测试/覆盖率报告和可选 NuGet 包（保留 14 天）。工作流注入 `SONAR_TOKEN` 与 `NUGET_*` 组织密钥，权限仅为 `contents: read`。

## 故障排查

- **覆盖率总为 0 或包含测试代码**：确认测试实际带 `--collect "XPlat Code Coverage"` 且读取了 `coverlet.runsettings`；检查 `.coverreports/index.html` 的程序集列表，不应出现 `*.Tests` 或外部 Core。
- **本地没有打开报告**：自动化使用 `--openCoverage=false` 或直接读 `.coverreports/index.html`。
- **Sonar 跳过**：本地没有 `SONAR_TOKEN` 是预期行为；真实扫描结果以 GitHub Actions 的 Sonar 日志和 SonarCloud 项目为准。
- **包版本或依赖异常**：对照根 `versions.props`、`build/version.cake` 和 `dotnet pack` 输出，确认两个项目版本一致且 `RabbitMQ` 包依赖对应版本的 `Scorpio.DistributedEventBus`。
