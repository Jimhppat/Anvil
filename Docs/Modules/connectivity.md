# 硬件连接模块设计

| 项 | 内容 |
|---|---|
| 状态 | 核心层（第 2、3 节）已实现；硬件适配层、UI 层、启动程序未开始 |
| 日期 | 2026-12-22 |
| 技术栈 | .NET 10 / C# 14 |
| 架构 | 六边形架构（端口与适配器） |

---

## 1. 模块定位与整体结构

这个模块用来给项目里的各种硬件提供一套通用的 **连接、断开、断线重连和状态展示** 能力。按六边形架构分成 **核心层、硬件适配层、UI 层** 三块，最后由启动程序组装起来。

- **核心层就像板子上的连接控制器**：不管外面接进来的是串口、网口还是厂商 SDK，也不管设备叫什么名字、编什么号；只要有硬件通道接进来，核心层就负责让它连得上、断得干净、断了能自动重连、读写不撞车、状态能报出来。
- 连接管理按 **通道（Channel）** 划分，一条通道就是一条真正需要打开、关闭和重连的物理连接：
  - **独立设备**：1 台设备对应 1 条通道（比如单个网口设备、单独一根串口）。
  - **总线 / 网关设备**：多台从站号不同的设备共用 1 条通道（比如一根 RS-485 总线上挂多个不同从站号的设备）。

模块边界：
- **管什么**：建立通道连接、主动断开、通道断线后自动重连、查询状态、通知状态变化、保证读写和断开不撞车。
- **不管什么**：具体怎么读数据、怎么发指令、通信协议怎么解析，以及总线上单个从站是否掉电（这些归具体业务功能模块，不和通道通断搅在一起）。
- **代码怎么分层**：把串口换成网口，**要改的代码放硬件适配层，不用改的代码放核心层**。

```mermaid
flowchart LR
    UI["UI 层 (名称标签 / 界面展示与操作)"]
    Biz["其他业务模块"]

    subgraph Core["核心层 (不碰 UI / 硬件 / 编号与名称)"]
        In(["对外接口: IConnection"])
        Engine["通用受管连接 (ManagedConnection)"]
        Engine -.->|实现| In
    end

    Adapter["硬件适配层 (串口总线 / TCP 网关 / 厂商 SDK)"]
    Host["启动程序 (读配置 / 组装 / 退出清理)"]

    UI -->|调用与监听| In
    Biz -->|按需查状态| In
    Adapter -->|复用并包装| Engine
    Host -.->|组装| UI
    Host -.->|组装| Adapter
```

依赖方向只有一条规矩：**UI 层和硬件适配层都依赖核心层，核心层不认识它们。**

---

## 2. 连接状态与流程

```mermaid
stateDiagram-v2
    [*] --> Disconnected
    Disconnected --> Connecting: 点连接
    Connecting --> Connected: 连上了
    Connecting --> WaitingToRetry: 通道临时报错或超时
    Connecting --> Faulted: 通道硬错误或重试次数用完
    WaitingToRetry --> Connecting: 等完再试
    Connected --> WaitingToRetry: 通道意外断线(临时问题)
    Connected --> Faulted: 通道意外断线(硬错误)
    Connecting --> Disconnecting: 点断开
    Connected --> Disconnecting: 点断开
    WaitingToRetry --> Disconnecting: 点断开
    Disconnecting --> Disconnected: 释放完成
    Disconnecting --> Connecting: 释放完成(途中又点了连接)
    Faulted --> Connecting: 重新连接
    Faulted --> Disconnected: 点断开
```

| 状态 | 含义 |
|---|---|
| `Disconnected` | 未连接 |
| `Connecting` | 连接中 |
| `Connected` | 已连接 |
| `WaitingToRetry` | 等待重连 |
| `Disconnecting` | 断开连接中 |
| `Faulted` | 连接故障（已停止重试） |

### 三个常见流程

1. **主动连接**：点连接后进入 `Connecting`；连上就变成 `Connected`；如果是临时连不上或超时，进入 `WaitingToRetry` 过一会儿再试；如果是修不好的硬错误（比如参数填错、授权失败），直接变成 `Faulted` 停止重试。
2. **意外断线**：通道连得好好的突然断了（如串口线拔掉、网口断开），先把旧连接关干净；属于临时问题就进 `WaitingToRetry` 自动重连，属于硬错误就进 `Faulted`。自动重连只管把通道重新接上，不会自动接着执行断线前的业务操作。
3. **主动断开**：点断开后停掉正在进行的连接或等待，进入 `Disconnecting`，取消正在进行的读写并等它安全退出，再关掉底层句柄，完成后回到 `Disconnected`。

### 三条底线

1. **一条通道同时只能有一条活跃连接**：旧连接没关干净之前，不会开新连接。
2. **断开途中又点连接不乱套**：正在 `Disconnecting` 时如果马上又点“连接”，先等当前断开彻底关完，再自动开始新一轮连接；反复点时以最后一次为准。
3. **通道之间互不影响**：每条通道各跑各的，一条连不上或者卡住了，不会拖慢其他通道。

---

## 3. 核心层（只提供纯粹的连接能力）

代码在 `src/Anvil.Kernel/Connectivity`。核心层完全不存设备编号、显示名称或任何硬件地址，只放 **1 个对外接口 + 1 个通用受管连接类**，外加两个小配置类型。以后不管增删什么设备、怎么改名称和接口类型，核心层代码一行不用动。

### 3.1 给 UI 和上层用的接口：`IConnection`

```csharp
public interface IConnection
{
    ConnectionState State { get; }
    int RetryCount { get; }
    string? LastError { get; }

    /// 请求连接通道（立即返回，不卡界面，重复调用安全）
    void Connect();

    /// 断开通道并等在途读写与底层资源关干净（重复调用安全）
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// 状态变化时触发
    event Action<IConnection>? StateChanged;
}
```

三点说明：
- `Connect()` 调完立刻返回，只负责启动连接和自动重连，不会因为硬件没开机把界面卡住。
- 如果调用方给 `DisconnectAsync` 传了超时并提前取消，只会结束调用方的等待，后台仍会把底层句柄安全释放干净。
- `StateChanged` 可能在任意线程触发，收到后直接读当前属性；处理时尽快返回，不要在里面同步阻塞等断开完成，否则会互相等死。

### 3.2 核心层通用连接类：`ManagedConnection<TSession>`

`ManagedConnection<TSession>` 实现 `IConnection` 和 `IAsyncDisposable`，用来直接包住底层会话对象 `TSession`（只要 `TSession` 能 `DisposeAsync` 就行，核心层完全不认识串口、网口或 SDK）。

```csharp
// 示意签名：展示核心层负责什么、适配器只需要传入什么
public sealed class ManagedConnection<TSession> : IConnection, IAsyncDisposable
    where TSession : IAsyncDisposable
{
    public ManagedConnection(
        ConnectionPolicy policy,
        Func<Action<string>, CancellationToken, Task<TSession>> openAsync,
        Func<Exception, ErrorKind> classifyError,
        ILogger? logger = null,
        TimeProvider? time = null);

    /// 在当前活跃会话上安全执行一次有返回值的硬件操作（给硬件适配层内部调用）
    public Task<TResult> ExecuteAsync<TResult>(
        Func<TSession, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default);

    /// 在当前活跃会话上安全执行一次无返回值的硬件操作（如只发控制指令）
    public Task ExecuteAsync(
        Func<TSession, CancellationToken, Task> action,
        CancellationToken cancellationToken = default);
}
```

内部分两块：`ManagedConnection` 管状态流转和自动重连；内部类 `SessionLink` 管单个会话的打开、读写排队和关闭，每次重连都换一个新的。外部只会用到前者。

它把所有脏活累活一次性收口：
- **统一管生命周期**：打开、断开、超时、指数退避重连、状态通知、程序退出清理，所有硬件直接复用，不用重复写。
- **读写和断开不撞车**：业务读写统一走 `ExecuteAsync`——未连接、或读写途中通道断开，都抛 `IOException`；断开时会取消在途读写，等它退出后再关底层端口，不会撞车；同一通道的读写一律串行排队，多从站不会同时往串口写数据打架。
- **读写报错自动联动重连**：`ExecuteAsync` 抓到异常时交给 `classifyError` 判断，该重连就立刻关旧会话并重连，不该重连就只把失败返给业务方；两种情况业务方拿到的都是原始异常。调用方自己取消的不算通道故障。

### 3.3 错误三分类与重试设置

| 类型 | 作用 |
|---|---|
| `ErrorKind` | 把报错分成 3 类：<br>1. `ChannelTransient`：通道临时问题（如拔线、断网、连接被拒）→ 关旧会话并自动重连<br>2. `ChannelPermanent`：通道硬错误（如参数错、缺驱动、授权失败）→ 停止重试进 `Faulted`<br>3. `OperationFailed`：单个从站超时或业务错 → **不动通道连接**，只把失败返给本次读写；如果是打开通道时报的，按临时问题重试 |
| `ConnectionPolicy` | 连接和重试设置：单次超时（默认 5 秒）、首次重连间隔（默认 1 秒）、最长间隔（默认 30 秒）、最多连续重试几次（首次连接不算，不填则一直试） |

### 3.4 重试规则与日志

- 连上之后，重试次数清零；刚打开就断了的不算连上。
- 连着的时候突然断了，先等一次初始间隔（默认 1 秒）再重连，防止闪断时不停空转。
- 连续连不上时，等待时间逐次翻倍（1 秒、2 秒、4 秒……封顶 30 秒）。
- 所有超时和等待用 .NET 自带的 `TimeProvider`，单元测试可直接换假时间，不用真等。
- 核心层允许引用轻量的 `Microsoft.Extensions.Logging.Abstractions`（`ILogger`），记录状态变化、重连等待、释放和报错；由启动程序在创建 `ILogger` 时带上通道名（如 `CreateLogger("RS485总线-1")`），这样核心层不用存编号也能在日志里一眼分清是哪条线。

---

## 4. 硬件适配层（具体怎么连硬件）

### 4.1 常见通道各自管什么

| 通道适配器 | 会话 `TSession` 里面包什么 | 怎么发现断线 | 典型错误分类 |
|---|---|---|---|
| 串口 / RS-485 总线 | 打开后的串口 / Modbus 主站会话 | 读写报端口错误（或系统串口断开） | 端口错误/拔线 → `ChannelTransient`<br>参数错/无权限 → `ChannelPermanent`<br>单个从站没回包 → `OperationFailed` |
| TCP / 网关 | `TcpClient` / 协议客户端 + 可选心跳 | 读写报网络错，或心跳超时调 `reportLost` | 连不上/断网/心跳超时 → `ChannelTransient`<br>地址格式错/设备不匹配 → `ChannelPermanent`<br>单从站业务报错 → `OperationFailed` |
| 厂商 SDK | SDK 会话句柄（同步阻塞接口包成异步） | 调用报错，或 SDK 断线回调调 `reportLost` | 离线/总线忙 → `ChannelTransient`<br>缺驱动/授权失败 → `ChannelPermanent`<br>单次指令执行失败 → `OperationFailed` |

### 4.2 写适配器只要做好 4 件事

并发锁、状态机、重连循环、关闭防撞车都已经由 `ManagedConnection<TSession>` 兜底，写适配器只关注硬件本身：

1. **打开和清理干净**：`openAsync` 要响应 `CancellationToken`，打开中途失败把半成品句柄关掉，打开时读取最新配置，并且关掉 SDK 自带的自动重连（重连统一归核心层管）。`TSession.DisposeAsync` 要能安全重复调用、不卡死。
2. **报错分类准确**：按 `ErrorKind` 分清“整条通道断了”和“单个从站超时”——某个从站号没回复只返 `OperationFailed`，绝不把同总线上的其他正常从站拖下水。
3. **有被动断线就通知，没有不硬造**：TCP 心跳或厂商 SDK 如果能主动察觉断线，调一下传入的 `reportLost("原因")` 即可；纯 RS-485 串口如果没有独立的物理心跳，不用硬造假心跳，读写碰到端口错误自然会触发重连。
4. **读写和打开都要能被取消**：核心层会一直等它们退出，才敢关端口和开新连接，不会强行关闭。底层接口不理会 `CancellationToken` 的（比如某些串口读取），适配器要自己设读写超时或在取消时打断它，否则断开会卡在 `Disconnecting`。传给 `ExecuteAsync` 的操作里不要再调 `ExecuteAsync`，也不要等断开完成。

### 4.3 一条总线挂多个从站时，代码怎么拆

不要把一条总线和下面所有设备的业务塞进同一个大类，拆成两小块最清楚：

- **通道适配器**（如 `Rs485BusChannel`）：内部包着 `ManagedConnection<SerialSession>`，对外提供两个东西——把 `IConnection` 露给 UI 管通断；给业务适配层提供带串行排队的收发方法（内部直接走 `ExecuteAsync`）。
- **从站业务适配器**（如 `TemperatureReader` 走从站 1、`MotorController` 走从站 2）：各自实现自己的业务接口，注入同一条通道适配器，发请求时带上各自的 `SlaveId`。

业务代码可以顺手看一眼 `IConnection.State` 给界面提示，但不能假定“已连接就一定成功”，每次读写照常处理失败。

---

## 5. UI 层（自己贴名字标签，只接 `IConnection`）

核心层不存编号和显示名，UI 层用一个小条目把外部配置的显示名和 `IConnection` 配对起来，完全不碰串口、网口和厂商 SDK：

```csharp
// UI 侧的展示条目：名称来自配置，连接能力来自核心层
public sealed record ChannelItem(string DisplayName, IConnection Connection);
```

- **显示内容**：连接管理界面绑定一组 `ChannelItem`，每条通道显示 `DisplayName`、当前状态（`State`）、重试次数（`WaitingToRetry` 时显示 `RetryCount`）和最近报错（`LastError`）。总线上某个从站是否掉电或无响应，由具体业务界面或读写报错提示，不和通道通断混在一起。
- **按钮控制**：
  - `Disconnected`：可点“连接”。
  - `Connecting`、`Connected`、`WaitingToRetry`：可点“断开”。
  - `Disconnecting`：按钮置灰，等断开完成。
  - `Faulted`：提示错误原因，可点“重新连接”或“断开”。
- **界面刷新**：界面打开时直接读取每条 `Connection` 的当前属性渲染，并订阅 `Connection.StateChanged` 事件（关页面时取消订阅）；回调里由 UI 层自己切回界面线程刷新，核心层不管 UI 线程。

---

## 6. 程序组装与本期范围

### 6.1 启动、退出与后续扩展

- **启动时**：读配置（通道显示名、COM 口 / IP / 波特率、从站号、重试设置）→ 给每条通道创建带通道名的 `ILogger` 和对应的通道适配器 → 把 `ChannelItem(DisplayName, channel.Connection)` 列表交给 UI，把总线通道注入给挂在下面的各个从站业务适配器 → 配置了开机自动连的通道调一次 `Connect()`。
- **退出时**：对所有通道的 `ManagedConnection` 调用 `DisposeAsync()`（加上总超时），统一停掉重连循环、取消并等在途读写收尾、关干净底层端口和 SDK 句柄。
- **以后想支持界面改 COM 口 / IP**：因为 `openAsync` 每次打开都能读最新配置，以后加配置修改功能时，改完配置断开再连就行，不用推翻这套设计。
- **文档怎么扩展**：这份文档一直作为连接模块的总说明；以后如果某款硬件（比如特定 PLC 或相机 SDK）的协议、寄存器特别长，再单独写一份子文档从这里链出去。

### 6.2 本期已确认范围

- **支持多从站共用一条总线**：统一按“通道”管理物理通断；独立设备 1 对 1，总线设备 1 对多。
- **本期不做运行期动态增删通道**：通道配置在启动时读取固定，以后真需要热加载再补动态列表。
- **本期不做开机阻塞等待就绪**：启动后各模块按需查状态或处理读写失败，不卡住启动流程；以后真需要再在外层补等待逻辑。

> **落地建议**：先选一条真实总线（挂 1~2 个从站）或一台真实设备，走通“打开通道 → 给不同从站号发读写请求 → 拔线自动重连 → 单从站断电不影响同总线其他从站 → 界面刷新”，跑顺后再往外铺开。
