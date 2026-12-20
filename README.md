# Scorpio.DistributedEventBus

[![CI](https://github.com/project-scorpio/Scorpio.DistributedEventBus/actions/workflows/ci.yml/badge.svg)](https://github.com/project-scorpio/Scorpio.DistributedEventBus/actions/workflows/ci.yml)

Scorpio 的分布式事件总线：在发布方和消费方之间可靠地传递事实事件。核心包只负责事件命名、序列化、分发、重试与生命周期；RabbitMQ 包负责把消息持久化到 Broker，并在确认交付结果后才移除消息。

> 这是从旧 Scorpio 的 RabbitMQ 事件能力拆分出的独立仓库，不是进程内 `Scorpio.EventBus` 的封装。旧仓库仍保留原实现；迁移说明见下文。

## 特性

- **传输无关的应用层总线**：`IDistributedEventBus`、`IDistributedEventTransport` 与 DI 扩展位于 `Scorpio.DistributedEventBus`。
- **显式事件名**：用 `[DistributedEventName("orders.order-paid.v1")]` 声明稳定的线上名称；未声明时使用事件类型的完整名称。
- **至少一次投递**：处理器必须幂等；重试是在应用层发布同一条消息的下一次投递副本，不是 Broker 端的本地重入队。
- **有限重试和死信**：默认最多投递 3 次、每次重试前等待 1 秒。达到上限或消息格式错误时拒绝且不重新入队，交给 RabbitMQ 死信拓扑保存。
- **托管订阅**：通过 `AddDistributedEventHandler<TEvent, THandler>()` 注册的处理器由 HostedService 在应用启动时订阅，每次交付在独立的 DI Scope 中解析处理器。
- **RabbitMQ 可靠性**：Publisher Confirm、mandatory 发布、持久化消息、手动 Ack/Nack 和可配置 Prefetch。

## 包

| 包 | 目标框架 | 职责 |
| --- | --- | --- |
| `Scorpio.DistributedEventBus` | `net10.0` | 事件契约、事件名、序列化、应用层重试、DI 与托管生命周期 |
| `Scorpio.DistributedEventBus.RabbitMQ` | `net10.0` | RabbitMQ 连接适配、拓扑声明、发布确认、消费与结算 |

两个包同版本发布，当前预览版本为 `0.1.0-preview.1`。包产物由构建流水线生成；在新仓库的首次 NuGet 发布完成前，请从源码或流水线 artifact 引用。

## 快速开始

先引用两个包（或引用本仓库中的两个源项目）。事件与处理器：

```csharp
using Scorpio.DistributedEventBus;

[DistributedEventName("orders.order-paid.v1")]
public sealed record OrderPaid(Guid OrderId, decimal Amount);

public sealed class OrderPaidHandler : IDistributedEventHandler<OrderPaid>
{
    public Task HandleAsync(OrderPaid eventData, CancellationToken cancellationToken = default)
    {
        // 按 OrderId 做幂等检查，再在同一业务事务内推进本地状态或发件箱。
        return Task.CompletedTask;
    }
}
```

在 `Program.cs` 中注册总线、RabbitMQ 传输和依赖注入处理器：

```csharp
using Microsoft.Extensions.DependencyInjection;
using Scorpio.DistributedEventBus;
using Scorpio.DistributedEventBus.RabbitMQ;

var builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddScorpioDistributedEventBus(options =>
    {
        options.MaxDeliveryAttempts = 5;
        options.RetryDelay = TimeSpan.FromSeconds(2);
    })
    .AddRabbitMq(options =>
    {
        options.HostName = "rabbitmq.internal";
        options.Port = 5672;
        options.VirtualHost = "/orders";
        options.UserName = "orders-consumer";
        options.Password = "use-your-secret-store";
        options.ExchangeName = "orders.events";
        options.QueueName = "billing.order-paid";
        options.DeadLetterExchangeName = "orders.events.dead-letter";
        options.DeadLetterQueueName = "billing.order-paid.dead-letter";
        options.PrefetchCount = 16;
    });

builder.Services.AddDistributedEventHandler<OrderPaid, OrderPaidHandler>();

await builder.Build().RunAsync();
```

发布事件：

```csharp
public sealed class CheckoutService(IDistributedEventBus eventBus)
{
    public Task CompleteAsync(Guid orderId, decimal amount, CancellationToken cancellationToken)
        => eventBus.PublishAsync(new OrderPaid(orderId, amount), cancellationToken);
}
```

也可以直接订阅回调；释放返回值只移除当前进程中的回调，不影响其他处理器：

```csharp
using var subscription = await eventBus.SubscribeAsync<OrderPaid>(async (message, cancellationToken) =>
{
    await ledger.RecordAsync(message.OrderId, message.Amount, cancellationToken);
});
```

### 不用 HostedService 时

`AddScorpioDistributedEventBus` 会注册单例 `IDistributedEventBus` 和 `IHostedService`。在只构建 `ServiceProvider` 的控制台程序或测试中，托管服务不会自动启动；直接通过 `SubscribeAsync<TEvent>()` 注册回调即可触发 RabbitMQ consumer 的启动。不要同时在 HostedService 自动订阅和手工注册里重复处理同一事件，否则同一进程内会调用多次。

## 执行模型

```mermaid
flowchart LR
    P["发布方 IDistributedEventBus"] --> E["DistributedEventMessage"]
    E --> T["RabbitMqEventTransport"]
    T --> X["orders.events direct exchange"]
    X --> Q["billing.order-paid durable queue"]
    Q --> C["消费方 RabbitMqEventTransport"]
    C --> D["DefaultDistributedEventBus"]
    D --> H1["回调 / 第一个处理器"]
    D --> H2["回调 / 下一个处理器"]
    X -. "Nack requeue=false" .-> DLX["dead-letter fanout exchange"]
    DLX --> DLQ["dead-letter queue"]
```

1. `PublishAsync<TEvent>` 先取得事件名，再按发布时的编译期事件类型序列化载荷。默认使用 `JsonSerializerDefaults.Web`；两侧应引用同一事件契约并保持序列化设置一致。`MessageId` 是新生成的 Guid，`OccurredAt` 是 UTC 时间，初始 `DeliveryAttempt` 为 1。
2. RabbitMQ 传输把应用消息包装为版本 1 的信封，向 direct exchange 以事件名作为 routing key 发布持久化消息。适配器启用 Publisher Confirm，并把 Broker 不接受的消息视为发布失败。发布副本沿用原 `MessageId`，仅递增 `DeliveryAttempt`。
3. 队列接收消息后，传输反序列化并校验信封版本、事件名与 routing key 一致、载荷、消息标识及投递次数。格式错误时记录警告，Nack 且不重新入队，由死信交换机接收。
4. 应用层把同一事件的全部处理器按注册顺序依次调用。每个 DI 处理器在独立 Scope 中解析一次；任一处理器抛错（取消除外）即停止本轮后续处理器，进入重试逻辑。回调抛错同理。
5. **成功**（所有处理器返回）则 Ack 原交付。**应用层失败且还能重试**时，先等待 `RetryDelay`，把 `DeliveryAttempt + 1` 的副本重新发布到同一 exchange；重新发布成功后 Ack 原交付。**达到 `MaxDeliveryAttempts`** 或**重试发布本身失败**时，不确认原消息，RabbitMQ 会重新投递给消费者；若原交付被拒绝且不重入队，则进入死信。
6. 消费者关闭时若取消令牌已取消，未完成交付不结算，由 Broker 在该 channel 关闭后重新投递。

这些边界意味着：成功处理后、Ack 前进程崩溃会重复投递；重试副本与原交付之间也可能产生重复。处理器必须幂等，通常按 `MessageId` 或业务幂等键去重。本库不提供事务性发件箱、恰好一次语义或跨消息排序保证。

## RabbitMQ 拓扑与部署注意

传输首次发布或订阅时惰性创建一条连接、发送 channel 和消费 channel，并声明所有名称均为 durable：

```mermaid
flowchart TD
    subgraph Broker["RabbitMQ virtual host"]
        EX["direct exchange：ExchangeName"] -->|"routing key = eventName"| Q["queue：QueueName"]
        Q -->|"x-dead-letter-exchange"| DX["fanout exchange：DeadLetterExchangeName"]
        DX -->|"routing key dead-letter"| DQ["queue：DeadLetterQueueName"]
    end
    PUB["publisher channel（confirm）"] --> EX
    Q --> CON["consumer channel：PrefetchCount / manual ack"]
    CON -->|"Nack requeue=false"| DX
```

- 四个名称必须是不同的、非空的 broker 名称，最长 255 个字符，不能以保留前缀 `amq.` 开头。
- 同一个 `RabbitMqOptions` 实例内所有事件共用一条 `QueueName`，由传输内部路由分发到事件名对应的处理器。若要让不同服务各自收到同一条事件，应为每个服务或消费组配置**不同的队列名**（可以使用同一 exchange 与自己订阅的 routing key）。相同队列名上的多个实例是竞争消费者，每条消息只由其中一个实例处理。
- RabbitMQ transport 每个实例只接受一个底层交付处理器；多个业务回调或 DI 处理器仍由应用层总线在同一传输上分发。
- 死信队列只保存达到上限或格式错误的消息，不会自动重放。重放前应先检查日志、修复消费者，并考虑保留原 `MessageId` 与应用层幂等记录。
- 预览实现没有典型的延迟重试队列（TTL + DLX 调度）：应用层先等待再发布副本。原交付在重试等待期间保持未确认；若进程在这段时间崩溃，Broker 可能在连接关闭后重新投递原投递次数，消费者需要用幂等和可观测指标应对。
- 未实现自动重连编排之外的确认丢失恢复；Ack/Nack 失败会记录警告，不伪装为成功。生产部署前应通过真实 RabbitMQ 做确认、死信和宕机恢复验收。

## DI 注册语义

- `AddScorpioDistributedEventBus(configure?)` 返回 `IDistributedEventBusBuilder`。重复调用保留首次总线选项；`AddRabbitMq(configure?)` 重复调用同样保留首次 RabbitMQ 选项。`AddScorpioDistributedEventBusRabbitMq` 是一次完成两者的便捷入口，也保留首次选项。
- `AddDistributedEventHandler<TEvent, THandler>(lifetime = Transient)` 支持 Transient、Scoped、Singleton。每次调用都登记一个独立的订阅，即使事件和处理器类型相同。HostedService 启动时按登记顺序订阅。
- 直接 `SubscribeAsync<TEvent>()` 也登记一个独立回调。同一进程同一事件多次注册共享一次底层传输订阅。释放某次订阅只移除该回调。
- 发布空事件、空处理器或释放后继续发布/订阅会抛参数或对象已释放异常；选项校验在注册时立即失败。

## 配置项

`DistributedEventBusOptions`

| 属性 | 默认值 | 说明 |
| --- | --- | --- |
| `MaxDeliveryAttempts` | `3` | 包含首次交付在内的总尝试次数，至少为 1 |
| `RetryDelay` | `1s` | 应用层重试发布前等待，不能为负；0 表示不等待 |
| `SerializerOptions` | `JsonSerializerDefaults.Web` | 载荷序列化/反序列化选项，不能为 null |

`RabbitMqOptions`

| 属性 | 默认值 | 说明 |
| --- | --- | --- |
| `HostName` | `localhost` | 非空 |
| `Port` | `5672` | 1–65535 |
| `VirtualHost` | `/` | 非空 |
| `UserName` / `Password` | `guest` / `guest` | 生产环境请从密钥配置注入 |
| `ExchangeName` | `scorpio.distributed-events` | durable direct exchange |
| `QueueName` | `scorpio.distributed-events` | durable 主队列，建议按消费方/消费组显式命名 |
| `DeadLetterExchangeName` | `scorpio.distributed-events.dead-letter` | durable fanout exchange |
| `DeadLetterQueueName` | `scorpio.distributed-events.dead-letter` | durable 死信队列 |
| `PrefetchCount` | `16` | 消费 channel 的最大未确认交付数，至少为 1 |

## 从旧 Scorpio 迁移

旧分布式能力分散在 `Scorpio.EventBus.RabbitMQ` 与 RabbitMQ 客户端设施中，依赖旧 `Scorpio.EventBus` 和旧容器。新仓库改为独立的 `net10.0` 包，使用 `Microsoft.Extensions.DependencyInjection`，不引用旧组件。

1. 用 `IDistributedEventBus` 注入点替换旧发布器和旧订阅入口；消息类型改为实现 `IDistributedEventHandler<TEvent>` 或在 HostedService 场景外使用回调。
2. 给所有已发布事件加上稳定的 `[DistributedEventName]` 并保留版本后缀。旧系统若仍消费这些消息，需要按旧线格式做双写/过渡部署；本预览包不能直接假定与原 `EasyNetQ` 线上格式互通。
3. 把旧 RabbitMQ 连接和队列配置映射到 `RabbitMqOptions`。原配置中的凭据不要复制到仓库，改为配置中心或环境变量。
4. 旧处理器改为幂等；核对并发竞争队列、手动 Ack、重试上限、死信队列和进程关闭语义。先在旁路队列验证事件契约和序列化，再切换生产订阅。
5. 删除旧包引用后再移除不再使用的旧传输设施；旧仓库作为历史实现保留。

## 仓库结构

```text
src/
  Scorpio.DistributedEventBus/          核心契约、默认分发器、选项与 DI
  Scorpio.DistributedEventBus.RabbitMQ/ RabbitMQ 适配与传输
test/
  Scorpio.DistributedEventBus.Tests/          核心行为测试
  Scorpio.DistributedEventBus.RabbitMQ.Tests/ 延迟/结算/拓扑/DI 测试（伪 Broker，无外部依赖）
docs/
  build-and-release.md 构建、覆盖率与发布
  verification.md      验证证据与已知边界
build/                  Cake 构建脚本与版本规则
```

测试不要求本机运行 RabbitMQ：适配器测试在内存中模拟 Broker 交付和失败。真实 RabbitMQ 互操作仍是首次发布前需要补充的验收项，详见 [验证记录](docs/verification.md)。

## 开发

要求 .NET SDK `10.0.100`；首次构建会还原 Cake、ReportGenerator、SonarScanner 等本地工具。PowerShell 执行策略较严格时使用：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 --openCoverage=false
```

默认构建会逐项目编译、运行全部测试、生成覆盖率报告；详见 [构建与发布](docs/build-and-release.md)。

## 许可证

[MIT](LICENSE)
