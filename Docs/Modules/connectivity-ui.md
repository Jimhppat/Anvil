# 硬件连接模块 — 前端（UI）对接说明

| 项 | 内容 |
|---|---|
| 面向读者 | 前端 / 界面开发（Avalonia、WPF 等 UI 层）与启动组装开发 |
| 后端状态 | 核心层（`Anvil.Kernel`）与串口 / TCP 通道（`Anvil.Hardware`）已就绪，可直接对接 |
| 底层设计 | 通道原理与状态机总览见 [硬件连接模块设计](connectivity.md) |

---

## 1. 对接边界（前端引什么、不管什么）

1. **项目引用**：UI 项目 **只引用 `src/Anvil.Kernel`**（命名空间 `Anvil.Kernel.Connectivity`），**不要引用 `Anvil.Hardware`**。UI 层完全不需要知道底层是串口 `COM3`、网口 `192.168.1.10` 还是厂商 SDK。
2. **什么是“一条通道”**：连接管理列表按 **物理通道** 展示，不按设备数量展示：
   - **独立设备**：1 台设备 = 列表中 1 行（如一台网口相机）。
   - **总线 / 网关**：多台从站共用 1 条总线 = 列表中也只有 **1 行**（如“温控 RS-485 总线”）。总线上单台从站掉电超时，物理总线依然是 `Connected`；单台从站的通信报错由具体业务页面提示，不混在连接列表里。
3. **显示名称谁提供**：`Anvil.Kernel` 不存通道名和编号。启动程序读取配置后，把“显示名称 + `IConnection`”配成一对交给 UI。
4. **本期范围**：通道列表在程序启动时固定传入，**本期不做运行期动态增删通道和界面改端口配置**。

```mermaid
flowchart LR
    Host["启动程序 (读配置并组装)"]
    UI["UI 层 (只依赖 Anvil.Kernel)"]
    Kernel["Anvil.Kernel (IConnection)"]
    HW["Anvil.Hardware (SerialChannel / TcpChannel)"]

    Host -.->|"传入 (DisplayName, IConnection) 列表"| UI
    Host -.->|创建与销毁| HW
    UI -->|读状态 / 调连接断开 / 听事件| Kernel
    HW -.->|内部实现| Kernel
```

---

## 2. 对接接口与字段契约

UI 层只需要用到 `Anvil.Kernel.Connectivity` 下的 **`IConnection`** 和 **`ConnectionState`**：

```csharp
namespace Anvil.Kernel.Connectivity;

public enum ConnectionState
{
    Disconnected,    // 未连接
    Connecting,      // 连接中（含首次连接与自动重连尝试中）
    Connected,       // 已连接
    WaitingToRetry,  // 连接失败或意外断线，正在倒计时等待下次自动重连
    Disconnecting,   // 正在断开（取消在途读写并关闭底层端口中）
    Faulted,         // 连接故障（遇到硬错误或重试次数耗尽，已停止自动重连）
}

public interface IConnection
{
    ConnectionState State { get; }
    int RetryCount { get; }
    string? LastError { get; }

    void Connect();
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    event Action<IConnection>? StateChanged;
}
```

推荐 UI 层（或公共启动契约）用一个轻量条目把名称与连接绑在一起：

```csharp
public sealed record ChannelItem(string DisplayName, IConnection Connection);
```

### 字段取值规则（前端可直接据此写绑定逻辑）

| 属性 | 类型 | 取值变化规则 |
|---|---|---|
| `State` | `ConnectionState` | 当前通道所处状态，初始为 `Disconnected`。 |
| `RetryCount` | `int` | 连续重连次数：<br>- 初始、手动调用 `Connect()` 刚启动时、连上进入 `Connected` 后、主动断开回到 `Disconnected` 后，均为 **`0`**。<br>- 每次进入 `WaitingToRetry` 时 **`+1`**（从 `1` 开始），并在随后的重连 `Connecting` 期间保持该值（可用来区分“首次连接中”和“正在第 N 次重连”）。<br>- 若重试耗尽进入 `Faulted`，保留停止前的重试次数。 |
| `LastError` | `string?` | 最近一次通道级错误摘要（如 `"连接超时（5 秒）。"`）：<br>- 初始、手动调用 `Connect()` 刚启动时、恢复 `Connected` 后、主动断开回到 `Disconnected` 后，均为 **`null`**。<br>- 在 `WaitingToRetry`（及随后的重连 `Connecting`）和 `Faulted` 状态下有值，可直接展示给用户。 |

> 单次业务读写超时或单个从站无响应**不会**写入 `LastError`，也不会改变通道 `State`。

---

## 3. 六种状态的界面展示与按钮控制对照表

| `State` | 建议状态文案 | 辅助信息展示 | 可点按钮 | 点击后调用 |
|---|---|---|---|---|
| `Disconnected` | 未连接 | 无 | **连接** | `connection.Connect()` |
| `Connecting` | `RetryCount == 0`：连接中…<br>`RetryCount > 0`：第 `RetryCount` 次重连中… | 若 `LastError` 非空可弱化保留上次原因 | **断开** | `await connection.DisconnectAsync()` |
| `Connected` | 已连接 | 正常在线 | **断开** | `await connection.DisconnectAsync()` |
| `WaitingToRetry` | 等待重连（已重试 `RetryCount` 次） | 展示 `LastError` | **断开**（取消重连） | `await connection.DisconnectAsync()` |
| `Disconnecting` | 断开中… | 无 | **全部置灰禁用** | 不响应点击，等变成 `Disconnected` |
| `Faulted` | 连接故障 | 醒目展示 `LastError` | **重新连接** / **断开** | 重新连接：`connection.Connect()`<br>断开（清除故障）：`await connection.DisconnectAsync()` |

补充说明：
- 在 `Faulted` 状态下点“重新连接”会立刻清掉旧报错并重新进入 `Connecting`；点“断开”则会立即清空 `LastError` 回到干净的 `Disconnected`。
- `Connect()` 和 `DisconnectAsync()` 内部都做了幂等与并发保护，就算用户手快连点两下也不会崩或开出双连接。

---

## 4. 事件订阅与线程注意事项（必看）

1. **必须切回 UI 线程刷新**：
   `StateChanged` 已由内核保证按状态变化的真实顺序串行触发，但它跑在**后台线程**。收到事件后请投递回界面线程（如 Avalonia 的 `Dispatcher.UIThread.Post`、WPF 的 `Application.Current.Dispatcher.BeginInvoke`），并在刷新时直接读取 `connection.State`、`RetryCount`、`LastError` 最新值。
2. **严禁在 `StateChanged` 回调里同步阻塞**：
   回调里只做状态读取和 UI 异步投递，**绝对不要**在回调里调 `DisconnectAsync().Wait()` 或 `.Result`，否则会造成死锁。
3. **打开页面先读一次初始值，关闭页面必须取消订阅**：
   `IConnection` 的生命周期贯穿整个程序运行期，可能在打开连接管理页面前就已经在后台连上了：
   - 页面 / ViewModel 初始化时：**先订阅 `StateChanged`，并立刻读一次当前属性渲染初始状态**。
   - 页面 / ViewModel 销毁时：**必须 `-=` 取消订阅 `StateChanged`**，否则长生命周期的 `IConnection` 会一直拽着已关闭页面的引用造成内存泄漏。
4. **`Connect()` 不阻塞，`DisconnectAsync()` 需 `await`**：
   - `Connect()` 只是发信号启动后台连接循环，瞬间返回，不会卡死界面。
   - `DisconnectAsync(ct)` 会等在途硬件读写安全收尾并关掉端口后才完成；如果前端传入超时 `CancellationToken` 提前取消等待，只会结束前端的 `await`，后台依然会把底层端口彻底释放并最终发出 `Disconnected` 事件。

### ViewModel 最小对接样板

```csharp
using Anvil.Kernel.Connectivity;

public sealed class ChannelRowViewModel : IDisposable
{
    private readonly IConnection _connection;
    private readonly Action<Action> _postToUiThread;

    public ChannelRowViewModel(string displayName, IConnection connection, Action<Action> postToUiThread)
    {
        DisplayName = displayName;
        _connection = connection;
        _postToUiThread = postToUiThread;

        _connection.StateChanged += OnConnectionStateChanged;
        RefreshFromSnapshot();
    }

    public string DisplayName { get; }
    public ConnectionState State { get; private set; }
    public int RetryCount { get; private set; }
    public string? LastError { get; private set; }

    public bool CanConnect => State is ConnectionState.Disconnected or ConnectionState.Faulted;
    public bool CanDisconnect => State is ConnectionState.Connecting
        or ConnectionState.Connected
        or ConnectionState.WaitingToRetry
        or ConnectionState.Faulted;

    public void Connect() => _connection.Connect();

    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        _connection.DisconnectAsync(cancellationToken);

    public void Dispose() => _connection.StateChanged -= OnConnectionStateChanged;

    private void OnConnectionStateChanged(IConnection _) =>
        _postToUiThread(RefreshFromSnapshot);

    private void RefreshFromSnapshot()
    {
        State = _connection.State;
        RetryCount = _connection.RetryCount;
        LastError = _connection.LastError;
        // 在此处触发 UI 框架的 PropertyChanged 通知
    }
}
```

---

## 5. 前端无硬件独立联调方法（Mock 数据）

前端组开发界面时**不需要插任何硬件，也不需要引用 `Anvil.Hardware`**。直接用 `Anvil.Kernel` 自带的 `ManagedConnection` 就能造出覆盖全部 6 种状态的假通道，测试各种转圈、重连计数和报错样式：

```csharp
using Anvil.Kernel.Connectivity;

public static class MockChannels
{
    private sealed class DummySession : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public static IReadOnlyList<ChannelItem> CreateDemoList() =>
    [
        // 1. 模拟 300ms 后正常连上的通道
        new("温控 RS-485 总线", new ManagedConnection<DummySession>(
            new ConnectionPolicy(),
            async (_, ct) =>
            {
                await Task.Delay(300, ct);
                return new DummySession();
            },
            _ => ErrorKind.ChannelTransient)),

        // 2. 模拟设备没开机、不断自动重连的通道（可测试 WaitingToRetry 与 RetryCount 递增）
        new("网口运动控制器", new ManagedConnection<DummySession>(
            new ConnectionPolicy { InitialRetryDelay = TimeSpan.FromSeconds(2) },
            async (_, ct) =>
            {
                await Task.Delay(400, ct);
                throw new IOException("目标主机 192.168.1.20:502 拒绝连接");
            },
            _ => ErrorKind.ChannelTransient)),

        // 3. 模拟配置硬错误、直接进 Faulted 的通道（可测试错误提示与手动重连/清除）
        new("扫码枪通道", new ManagedConnection<DummySession>(
            new ConnectionPolicy(),
            (_, _) => throw new ArgumentException("授权校验失败，请检查设备许可证"),
            _ => ErrorKind.ChannelPermanent)),
    ];
}
```

---

## 6. 后续启动程序组装参考（前后端合流点）

等 UI 页面完成后，在最终的启动程序（唯一同时引用 `Anvil.Kernel`、`Anvil.Hardware` 和 UI 项目的工程）里按如下方式组装与退出清理：

```csharp
using Anvil.Hardware.Channels;
using Anvil.Hardware.Channels.Serial;
using Anvil.Hardware.Channels.Tcp;
using Microsoft.Extensions.Logging;

// 1. 创建各条物理通道（每条物理总线/独立连接 new 一个实例）
var rs485Bus = new SerialChannel(
    new SerialChannelOptions
    {
        PortName = "COM3",
        BaudRate = 9600,
        InterFrameDelay = TimeSpan.FromMilliseconds(4),
    },
    loggerFactory.CreateLogger("温控RS485总线(COM3)"));

var gatewayTcp = new TcpChannel(
    new TcpChannelOptions
    {
        Host = "192.168.1.10",
        Port = 502,
    },
    loggerFactory.CreateLogger("主控网关(192.168.1.10)"));

IByteChannel[] channels = [rs485Bus, gatewayTcp];

// 2. 把 (显示名, IConnection) 列表交给前端 UI 层
ChannelItem[] uiItems =
[
    new("温控 RS-485 总线", rs485Bus.Connection),
    new("主控 TCP 网关", gatewayTcp.Connection),
];

// 3. 把 IByteChannel 注入给需要收发报文的业务设备模块（同一总线可注入给多个从站设备）
// ...

// 4. 需要开机自动连接的通道调一次 Connect()（立即返回，不卡启动界面）
foreach (var item in uiItems)
{
    item.Connection.Connect();
}

// 5. 程序退出时：并行释放所有通道（自动停重连、等在途读写收尾并关端口）
await Task.WhenAll(channels.Select(c => c.DisposeAsync().AsTask()))
    .WaitAsync(TimeSpan.FromSeconds(5));
```
