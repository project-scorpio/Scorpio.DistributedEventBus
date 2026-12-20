# 验证记录

本文件记录 `Scorpio.DistributedEventBus` 拆分迁移期间可复核的构建、测试与覆盖率结果。日期时间为 UTC+8。

## 本地基线（2026-12-20）

命令：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 --openCoverage=false
```

环境：Windows、.NET SDK 10.0.100、Cake 6.2.0、ReportGenerator 5.5.11。首次构建自动还原本地 Cake 工具。

| 项目 | 结果 | 耗时 |
| --- | --- | --- |
| `Scorpio.DistributedEventBus` 编译 | 成功，0 warning / 0 error | — |
| `Scorpio.DistributedEventBus.RabbitMQ` 编译 | 成功，0 warning / 0 error | — |
| `Scorpio.DistributedEventBus.Tests` | 34 通过 / 0 失败 / 0 跳过 | 约 0.37 秒 |
| `Scorpio.DistributedEventBus.RabbitMQ.Tests` | 40 通过 / 0 失败 / 0 跳过 | 约 0.70 秒 |
| 合计 | **74 通过 / 0 失败** | Cake 总耗时约 23 秒 |

ReportGenerator 读取两份测试运行生成的 OpenCover 文件，只包含两个产品程序集：

- 程序集：2；类：10；文件：9。
- 行覆盖：270 / 270 = **100%**。
- 分支覆盖：114 / 114 = **100%**。

本地构建没有 `SONAR_TOKEN`，因此 Sonar 任务按设计记录警告并跳过；本地结果不冒充 SonarCloud 结果。

## 覆盖的行为范围

- 事件命名：显式名称、默认完整类型名、非法名称/长度与空输入；CamelCase JSON 载荷往返。
- 订阅与分发：重复订阅不同处理器、按注册顺序调用、释放单个订阅、未知事件直接确认、非法载荷不调用处理器；重试副本保持 `MessageId` 并递增 `DeliveryAttempt`；达到上限或重试发布失败时的结算选择；处理成功后释放 DI Scope；默认选项校验与 HostedService 注册。
- RabbitMQ 选项：默认值、合法边界、四个 broker 名称的非法值及两两冲突、端口与 Prefetch 边界。
- RabbitMQ 传输（伪 Broker）：发布确认路径成功/失败与可重试；首次连接和 channel 创建失败的重试与逆序释放；重复订阅共用 consumer；不同回调拒绝复用 consumer；消息信封与 routing key 校验、持久化属性、Prefetch 和 dead-letter 拓扑；成功、DeadLetter、处理器异常、取消及畸形消息的结算；Ack/Nack 失败日志；关闭时取消 consumer 和释放资源。
- RabbitMQ DI：完整服务图解析、重复注册保留首次选项、缺少日志服务等异常路径。

## 首次真实流水线（2026-12-20）

首次推送 `main` 后，GitHub Actions CI run [50647187780](https://github.com/project-scorpio/Scorpio.DistributedEventBus/actions/runs/50647187780) 成功完成（Windows / .NET 10，约 2 分 39 秒）：

- Checkout、SDK 安装、`./build.ps1`、测试及报告上传均成功；artifact `test-results-1-1` 已上传。
- SonarScanner begin/post-processing 成功，真实上报了分析；SonarCloud 自动创建了 `project-scorpio_Scorpio.DistributedEventBus` 项目。
- 首次分析发现 SonarCloud 新项目的默认分支是 `master`，真实推送的 `main` 被当作短期分支；因此通过一次性治理工作流修正 Sonar 项目默认分支并重新分析，治理工作流随后从仓库删除。
- 第一次 CI 的推送是普通 main push，不执行 NuGet Publish，所以没有包 artifact 是预期行为。

本地 `dotnet pack` 另外验证了预览包内容（产物在 `.gitignore` 忽略的 `artifacts/`）：

| 包 | 版本 | 核对结果 |
| --- | --- | --- |
| `Scorpio.DistributedEventBus` | `0.1.0-preview.1` | nupkg/snupkg 均生成；含 README、MIT 表达与 net10.0 程序集 |
| `Scorpio.DistributedEventBus.RabbitMQ` | `0.1.0-preview.1` | nupkg/snupkg 均生成；nuspec 依赖同版本核心包、RabbitMQ.Client 7.3.1 和 Logging.Abstractions 10.0.0 |

## 尚未验证与限制

- 测试使用内存中的伪连接和伪 channel，不要求 RabbitMQ 服务。尚未在本轮执行真实 RabbitMQ 互操作/确认丢失/宕机恢复验收；发布生产版本前应补充。
- 本地预览版本尚未向公开 NuGet feed 推送；默认 push 只产出验证/测试 artifact，正式发布标签与 NuGet 密钥尚未验证。
- 旧 `Scorpio.EventBus.RabbitMQ` 的 EasyNetQ 线格式与旧容器不是本包的外部兼容层；旧系统过渡需双写或适配，详见 README。
