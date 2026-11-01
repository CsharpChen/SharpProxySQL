# SharpProxySQL.Proxy

MySQL 协议代理数据面：监听客户端连接、完成握手与代理账号认证、按项目路由读写流量，并复用后端连接。引用 `SharpProxySQL.Core`、`SharpProxySQL.Data`、`SharpProxySQL.MySql`。

- 项目整体说明：[根 README](../../README.md)
- 权威规格：[后端设计文档](../../docs/backend-design.md)（8、14 节）

---

## 结构

```
SharpProxySQL.Proxy/
├─ ProxyServer.cs            # TcpListener 生命周期、连接接受与并发上限
├─ ProxySession.cs           # 握手、命令循环、路由、事务与预处理语句状态
├─ MySqlPackets.cs           # 协议包编解码、能力/状态/命令常量
├─ BackendConnection.cs      # 单条后端连接（握手、认证、命令、Ping/Reset）
├─ BackendPool.cs            # 后端连接池、运行参数快照、后端健康熔断
└─ ProjectConfigProvider.cs  # 项目拓扑/账号/规则缓存（2s TTL）
```

## 会话流程

1. **监听**：`ProxyServer.StartAsync` 绑定端口；失败返回 `ProxyStartResult` 而不抛异常，API 继续运行。
2. **握手**：向客户端返回能力集（含 `CLIENT_DEPRECATE_EOF`、`CLIENT_PLUGIN_AUTH` 等），要求 `mysql_native_password`。
3. **项目解析**：从握手包 Database 匹配项目（不区分大小写）；缺失或项目停用返回 `1049`，代理关闭时既有会话 `2013`。
4. **代理账号认证**：按 `ProjectId + Username` 查询，校验 `MysqlNativePassword` 与允许 IP；失败统一 `1045`，不区分原因。
5. **路由**：事务 / `autocommit=0` / 会话状态 / 锁定读 / 写语句 / 多语句 → 主库；读流量按规则与策略选择从库，无健康从库回退主库。
6. **转发**：从 `BackendPool` 获取后端连接，转发命令与结果；写语句计入写失败统计，供自动故障转移触发。
7. **状态**：维护事务、`autocommit`、当前库、会话状态与预处理语句映射；客户端断开或服务停止时归还/丢弃后端连接。

## 运行参数

`ProxyRuntimeSettings` 默认值与设计 8.12 一致，可由系统设置热更新：

| 项 | 默认 | 超限语义 |
| --- | --- | --- |
| 最大连接数 | 500 | `1040` |
| 握手超时 | 10s | 关闭连接 |
| 空闲超时 | 8h | 关闭连接（不发错误） |
| 单包上限 | 16MB | `1153` |
| 查询大小 | 1MB | `1153` |
| 每会话预处理语句 | 1024 | `1461` |
| 后端获取超时 | 5s | `2013` |

后端连接按 `(ConnectionId, Database, Charset)` 复用；`BackendHealthTracker` 对连续失败的节点退避并降低探测频率，避免故障从库拖垮读路径。

## 与其他层的关系

- `ProjectConfigProvider` 直接读取 SQLite 中的项目、连接、账号、路由配置，缓存 2 秒；控制台修改配置后最多 2 秒生效。
- 故障转移期间由 `ProxyRuntimeState` 标记项目切换与写纪元，在途写请求识别目标变化后按新主库重放/失败返回。
- 不依赖 `MySqlControlPlane` 作为后端客户端：代理使用自研协议实现，`MySqlConnector` 只用于控制面。

## 构建与运行

```bash
dotnet build src/SharpProxySQL.Proxy/SharpProxySQL.Proxy.csproj
```

类库，无独立入口；由 `SharpProxySQL.Api` 在启动末段创建并 `StartAsync`。端口来自 `Proxy:Port`（Development 33061，默认 33060），修改后需在系统设置重启代理。

## 相关项目

[Api](../SharpProxySQL.Api/README.md) · [Core](../SharpProxySQL.Core/README.md) · [Data](../SharpProxySQL.Data/README.md) · [MySql](../SharpProxySQL.MySql/README.md)
