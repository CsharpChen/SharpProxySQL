# SharpProxySQL.Core

领域核心库：实体、API 契约、SQL 路由引擎、安全组件与运行期共享状态。不依赖任何其他项目，被 `Data`、`MySql`、`Proxy`、`Api` 共同引用。

- 项目整体说明：[根 README](../../README.md)
- 权威规格：[后端设计文档](../../docs/backend-design.md)

---

## 目录

```
SharpProxySQL.Core/
├─ Entities/Entities.cs       # 全部持久化实体
├─ Contracts/                 # API 响应契约、审计记录契约
├─ Routing/                   # SQL 分类与路由决策
├─ Security/                  # 加密、脱敏、GTID、IP、MySQL 原生密码、连接串解析
└─ Runtime/                   # 进程内共享状态、指标、故障转移任务、健康快照
```

## 实体（`Entities/Entities.cs`）

| 实体 | 说明 |
| --- | --- |
| `Project` | 项目（= 代理连接串中的 Database，也是路由键） |
| `Connection` | 主/从连接，密码以 `enc:v1:` 密文存储 |
| `ProxyUser` | 项目级代理账号，`MysqlAuthString` 哈希、允许 IP 列表 |
| `AdminUser` | 控制台管理员（与控制台/代理凭据完全隔离） |
| `ReplicationRelation` / `ReplicationLink` | 主从复制关系与链路状态（含回归/切回标记） |
| `RoutingConfig` / `RoutingWeight` | 读写分离策略与从库权重 |
| `RoutingRule` | 项目自定义规则 + 内置规则停用覆盖 |
| `FailoverConfig` / `FailoverCandidate` | 自动故障转移配置与候选从库 |
| `SqlLog` | 已脱敏的 SQL 审计记录 |
| `GlobalSetting` | 全局设置键值 |

## 路由（`Routing/`）

- `SqlClassifier`：识别首关键字、读/写、会话状态语句、锁定读、多语句、`autocommit` 开关；路由与审计共用同一分类结果。
- `RoutingEngine`：按固定优先级决策：
  1. 事务 / `autocommit=0` → 主库；
  2. 会话状态语句（`USE`、`SET`、临时表等）→ 主库；
  3. `FOR UPDATE` / `FOR SHARE` 等锁定读 → 主库；
  4. 写语句、多语句 → 主库；
  5. 项目自定义规则（Id 倒序）→ 内置规则（Id 倒序）→ 读流量兜底；
  6. 从库不可用或对应内置读规则被停用时回退主库。
- 从库选择支持轮询与权重随机；正则按规则缓存，避免每条 SQL 重新编译。

## 安全（`Security/`）

| 类型 | 说明 |
| --- | --- |
| `ConnectionStringProtector` | AES-256-GCM，格式 `enc:v1:base64(nonce‖cipher‖tag)`，AAD 绑定用途 |
| `ConnectionStringParser` | 解析 / 规范化 / 指纹 / 掩码，拒绝非法连接串 |
| `SqlMasker` | 审计与日志脱敏：`IDENTIFIED BY/AS`、`SET PASSWORD`、连接串密码、Bearer Token 等 |
| `AdminPasswordHasher` | BCrypt 哈希与校验 |
| `MysqlNativePassword` | `*HEX(SHA1(SHA1(password)))` 生成与挑战校验 |
| `GtidSet` | GTID 集合解析、包含判断（故障转移追平校验） |
| `IpMatcher` | 代理账号允许 IP 匹配（`%`、IPv4/IPv6、localhost） |

约束：本层不写日志、不访问数据库；敏感值只在调用栈内传递，不缓存明文。

## 运行期状态（`Runtime/`）

| 类型 | 说明 |
| --- | --- |
| `ProxyRuntimeState` | 项目切换状态、写纪元、活跃会话句柄（踢会话/断开） |
| `MetricsCollector` | 每项目 30 分钟 QPS 桶 + 5 分钟用户/目标窗口 |
| `FailoverJobStore` | 故障转移任务与步骤快照（异步任务轮询） |
| `SupportState` | 连接测试票据、主库健康快照、复制状态缓存、失败计数 |
| `ServerTime` | 统一 UTC 时间与本地时区展示辅助 |

均为进程内状态，不持久化；重启后由数据库与服务重新建立。

## 构建

```bash
dotnet build src/SharpProxySQL.Core/SharpProxySQL.Core.csproj
```

无宿主入口，随 `SharpProxySQL.Api` 一起发布；不单独部署。

## 相关项目

[Api](../SharpProxySQL.Api/README.md) · [Data](../SharpProxySQL.Data/README.md) · [MySql](../SharpProxySQL.MySql/README.md) · [Proxy](../SharpProxySQL.Proxy/README.md)
