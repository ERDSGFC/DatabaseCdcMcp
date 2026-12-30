# MongoDB 详细使用文档

本文是 Database CDC MCP 的 **MongoDB** 专项说明：部署模式与前置条件、副本集配置、环境变量、监听与查询工具、事件字段及常见问题。项目总览见 [README.md](../README.md)，MySQL 说明见 [mysql.md](mysql.md)。

## 1. 使用边界（MongoDB）

- 基于官方 Change Streams，目标部署必须是**副本集（Replica Set）或分片集群（Sharded Cluster）**；单机 Standalone 不支持。
- 监听从创建 Change Stream 游标的时刻开始，不读取历史数据。
- 事件只保存在内存中，程序重启后不会恢复。
- 同一时间最多运行 32 个逻辑监听会话，所有会话共享**一条部署级 Change Stream 游标**。
- 单次监听时间范围为 1 到 3600 秒（最长 1 小时），默认 600 秒（10 分钟）。
- 单个会话最多保留 100000 个事件；默认上限为 1000 个事件；服务级保护上限为 `MONGODB_CDC_MAX_RETAINED_EVENTS`（默认 100000）。
- 单次读取最多返回 1000 个事件。
- 事件按 Change Stream 变更文档逐条投递，没有 MySQL 那样的数据库事务边界，也没有原始 SQL 文本。
- 四个只读查询工具用于查看集合元数据、当前文档快照与临时聚合分析，不读取历史变更流。

## 2. 准备 MongoDB

### 2.1 部署模式与 Change Streams

| 模式 | 组成 | Change Streams |
|---|---|---|
| Standalone（单机） | 单个 `mongod` | ❌ 不支持（无 oplog） |
| Replica Set（副本集） | 1 个 Primary + N 个 Secondary（+可选 Arbiter） | ✅ 任意数据节点 |
| Sharded Cluster（分片集群） | `mongos` + Config Servers（副本集）+ 多个 Shard（每个都是副本集） | ✅ 必须从 `mongos` 打开 |

本地开发使用单节点副本集即可，无需分片集群。

可以用 `mongosh` 判断目标部署模式：

```javascript
db.runCommand({ hello: 1 })
```

- 返回 `msg: "isdbgrid"` → 分片集群（当前连的是 `mongos`）。
- 有 `setName`（如 `"rs0"`）→ 副本集。
- 两者都没有 → Standalone，无法监听，需改造为副本集。

### 2.2 单节点副本集配置（本地开发）

在 `mongod.cfg` 中加入副本集配置（Windows 示例，数据/日志目录按实际安装位置调整）：

```yaml
storage:
  dbPath: E:\MongoDB\Server\6.0\data
systemLog:
  destination: file
  logAppend: true
  path: E:\MongoDB\Server\6.0\log\mongod.log
net:
  bindIp: 127.0.0.1
  port: 27017
replication:
  replSetName: "rs0"
```

重启 MongoDB 服务后，用 `mongosh` 初始化一次：

```powershell
mongosh "mongodb://127.0.0.1:27017/?directConnection=true"
```

```javascript
rs.initiate({ _id: "rs0", members: [{ _id: 0, host: "127.0.0.1:27017" }] })
rs.status()   // 确认 stateStr 为 PRIMARY
```

初始化完成后，客户端连接串必须带 `?replicaSet=rs0`。

### 2.3 多节点副本集要点

配置每个节点时：

- 所有节点的 `replication.replSetName` 必须相同，且使用同一大版本 MongoDB（例如全部 6.0）；不要混用 5.0 与 6.0。
- `net.bindIp` 必须包含其他节点可访问的地址（不能只写 `127.0.0.1`），例如 `localhost,192.168.1.10`；防火墙放行 `27017`，成员之间互相可解析可连通。官方建议用 DNS 主机名而非 IP（MongoDB 5.0+ 的 split-horizon 场景下纯 IP 节点会启动校验失败）。
- 成员数取奇数（推荐 3 个有数据节点，或 2 个数据节点 + 1 个 Arbiter），以保证选举有多数派。
- `rs.initiate()` 只在**一个**节点执行一次；`host` 必须是所有节点和客户端都能解析的地址：

```javascript
rs.initiate({
  _id: "rs0",
  members: [
    { _id: 0, host: "mongo1.example.net:27017", priority: 2 },
    { _id: 1, host: "mongo2.example.net:27017", priority: 1 },
    { _id: 2, host: "mongo3.example.net:27017", priority: 0 }
  ]
})
```

- 若已有单节点 `rs0`，在 Primary 上直接追加成员，不必重新 `rs.initiate()`：

```javascript
rs.add("mongo2.example.net:27017")
rs.add("mongo3.example.net:27017")
```

- 用 `rs.status()` 检查 `PRIMARY`/`SECONDARY` 与 `health`，用 `rs.conf()` 查看成员配置。

### 2.4 认证与网络暴露

默认 `bindIp: 127.0.0.1` 且未开启认证，只适合本机开发。对非本机开放时，必须启用访问控制：

- 所有副本集成员使用同一份 keyfile（6～1024 个 base64 字符），在配置中加入 `security.keyFile`；启用 keyfile 会同时开启成员内部认证和客户端 RBAC，生产环境官方推荐使用 X.509 证书。
- 顺序：先在未启用 keyfile 时通过 localhost 创建 `admin` 管理员用户 → 配置 keyfile 并重启所有成员 → 用管理员登录创建专用只读账号（例如对目标库授予 `read` 角色），再把账号密码写入 `MONGODB_CDC_URI`。
- 密码只放在 MCP 配置的 `env` 中，不通过任何 MCP tool 参数传递。

### 2.5 `replicaSet=rs0` 参数的作用

`?replicaSet=rs0` 是给客户端驱动的**拓扑声明与校验**：

- 驱动连上后执行 `hello`，发现全组成员并持续监控，写走 Primary、主节点切换后自动跟随；这是 Change Streams 能打开并恢复的基础。
- 驱动会核对服务端 `setName` 是否等于 `rs0`，不一致则拒绝连接，防止连错集群。
- 与 `directConnection=true` 相对：后者强制直连单节点拓扑，不适合监听（仅在 `rs.initiate()` 之前使用）。
- 它**不会把 Standalone 变成副本集**；服务端必须真的配置了 `replication.replSetName` 并成功 `rs.initiate()`。
- 分片集群连接 `mongos` 时不要拼 `replicaSet`（`mongos` 没有 `setName`）。

## 3. 配置桌面 MCP 客户端（MongoDB）

先按 [README.md 快速开始](../README.md#快速开始)发布程序。只增加 MongoDB 变量即可；不配置 `MONGODB_CDC_URI` 时，MongoDB 工具会提示未配置，不影响 MySQL 功能。

### 3.1 通用 JSON 配置

```json
{
  "mcpServers": {
    "database-cdc": {
      "command": "D:\\desktop\\DatabaseCdcMcp\\artifacts\\win-x64\\DatabaseCdcMcp.exe",
      "env": {
        "MONGODB_CDC_URI": "mongodb://127.0.0.1:27017/?replicaSet=rs0",
        "MONGODB_CDC_MAX_RETAINED_EVENTS": "100000"
      }
    }
  }
}
```

如需同时启用 MySQL 与 MongoDB，把两个 `env` 组的变量合并到同一个 `env` 中即可。

- `MONGODB_CDC_URI`：必填，指向副本集（带 `?replicaSet=<名称>`）或分片集群的 `mongos`；账号密码只放在这里。多节点副本集可列出多个种子节点，例如 `mongodb://mongo1:27017,mongo2:27017/?replicaSet=rs0`。
- `MONGODB_CDC_MAX_RETAINED_EVENTS`：可选，单个监听累计允许保存的最大事件数，默认 `100000`，必须是正整数。

修改环境变量后需要重启 MCP Server。

### 3.2 配置 Codex 使用此 MCP

Windows 默认配置文件为 `%USERPROFILE%\.codex\config.toml`（例如 `C:\Users\Administrator\.codex\config.toml`），在末尾加入：

```toml
[mcp_servers.database_cdc]
type = "stdio"
command = 'D:\desktop\DatabaseCdcMcp\artifacts\win-x64\DatabaseCdcMcp.exe'
args = []
startup_timeout_sec = 30

[mcp_servers.database_cdc.env]
MONGODB_CDC_URI = "mongodb://127.0.0.1:27017/?replicaSet=rs0"
MONGODB_CDC_MAX_RETAINED_EVENTS = "100000"
```

保存后完全退出并重新打开 Codex，或创建新任务（已运行的任务不会自动加载新工具）。配置文件中会保存连接串中的密码明文，请限制文件访问权限。

### 3.3 从源代码启动（开发者可选）

```json
{
  "command": "dotnet",
  "args": [
    "run",
    "--project",
    "D:\\desktop\\DatabaseCdcMcp\\src\\DatabaseCdcMcp\\DatabaseCdcMcp.csproj",
    "--no-build"
  ],
  "env": {
    "MONGODB_CDC_URI": "mongodb://127.0.0.1:27017/?replicaSet=rs0"
  }
}
```

要求本机已安装对应的 .NET SDK 且已构建。

连接成功后，客户端会额外发现以下 11 个 MongoDB 工具：

```text
start_mongodb_watch
get_mongodb_watch_events
get_mongodb_watch_status
get_mongodb_watch_sessions
get_mongodb_watch_targets
stop_mongodb_watch
delete_mongodb_watch
get_mongodb_collections
get_mongodb_collection_schema
get_mongodb_collection_data
execute_mongodb_query
```

## 4. 完整监听流程

### 第一步：启动监听

告诉 MCP 客户端：

```text
请监听 testdb 数据库的 events 集合 120 秒，只监听 insert 和 update，最多保留 100 个事件。
```

对应调用 `start_mongodb_watch`：

```json
{
  "database": "testdb",
  "collections": ["events"],
  "operations": ["insert", "update"],
  "durationSeconds": 120,
  "maxEvents": 100
}
```

返回示例：

```json
{
  "watchId": "a1b2c3d4...",
  "state": "starting",
  "startedAt": "2026-12-29T08:00:00+00:00",
  "expiresAt": "2026-12-29T08:02:00+00:00",
  "maxEvents": 100
}
```

`collections` 或 `operations` 省略时表示监听该数据库的所有集合 / 所有 `insert`、`update`、`delete` 操作（`replace` 归一化为 `update`）。

### 第二步：查询监听目标与状态

`get_mongodb_watch_targets` 返回当前处于 `starting` / `running` 的监听目标；`get_mongodb_watch_status` 传入 `watchId` 返回状态、`eventCount`、`finishedAt`、`finishReason` 和错误信息。

### 第三步：在监听期间写入数据

必须在监听启动之后执行写入，例如：

```javascript
use testdb
db.events.insertOne({ name: "widget", status: "created" })
db.events.updateOne({ name: "widget" }, { $set: { status: "paid" } })
db.events.deleteOne({ name: "widget" })
```

### 第四步：按序号读取事件

调用 `get_mongodb_watch_events`：

```json
{
  "watchId": "a1b2c3d4...",
  "afterSequence": 0,
  "limit": 100
}
```

首次用 `afterSequence: 0`，之后把上一次返回的 `nextSequence` 传回去。[事件字段说明](#6-事件字段说明)列出了各字段含义。

### 第五步：停止或删除会话

`stop_mongodb_watch` 会提前结束监听，已收集事件仍可通过 `get_mongodb_watch_events` 读取；`delete_mongodb_watch` 会先停止活动会话，再永久删除会话及其内存事件。

常见 `finishReason`：`duration_elapsed`、`max_events_reached`、`watch_event_limit_reached`、`stopped_by_user`、`stream_ended`、`server_shutdown`、`listener_error`。

## 5. 工具参数速查

### 监听工具

| 工具 | 参数 | 说明 |
|---|---|---|
| `start_mongodb_watch` | `database`（必填） | 要监听的 MongoDB 数据库名 |
| | `collections` | 集合名数组；为空表示全部集合 |
| | `operations` | `insert`、`update`、`delete`；为空表示全部 |
| | `durationSeconds` | 1～3600，默认 600 |
| | `maxEvents` | 1～100000，默认 1000 |
| `get_mongodb_watch_events` | `watchId`（必填）、`afterSequence`（默认 0）、`limit`（1～1000，默认 100） | 分页读取已捕获事件 |
| `get_mongodb_watch_status` | `watchId` | 查看状态与统计 |
| `get_mongodb_watch_sessions` | 无 | 列出内存中所有会话 |
| `get_mongodb_watch_targets` | 无 | 列出当前活动监听目标 |
| `stop_mongodb_watch` | `watchId` | 停止活动监听 |
| `delete_mongodb_watch` | `watchId` | 删除会话及内存数据 |

### 查询工具

| 工具 | 参数 | 说明 |
|---|---|---|
| `get_mongodb_collections` | `database`（必填）、`collectionNamePrefix`、`collectionNameLike`、`limit`（默认 100）、`offset`（默认 0） | 列出集合/视图；前缀与 LIKE 模式互斥 |
| `get_mongodb_collection_schema` | `database`、`collection`（均必填） | 抽样最多 100 个文档推断字段路径与 BSON 类型 |
| `get_mongodb_collection_data` | `database`、`collection`（均必填）、`limit`（默认 100）、`offset`（默认 0） | 按 `_id` 升序分页读取当前文档 |
| `execute_mongodb_query` | `database`、`collection`、`pipeline`（均必填）、`limit`（默认 100）、`timeoutSeconds`（默认 30） | 执行单条只读聚合管道 |

## 6. 事件字段说明

- `sequence`、`eventId`：会话内递增序号与标识（格式 `watchId:sequence`）。
- `database`、`collection`：发生变化的数据库和集合。
- `operation`：标准化的 `Insert` / `Update` / `Delete`（`replace` 归一化为 `Update`）。
- `operationType`：原始 Change Stream 类型（`insert`、`update`、`delete`、`replace`）。
- `documentKey`：变更文档的 `_id`。
- `fullDocument`：插入、替换和更新后的完整文档。更新事件启用了 `updateLookup`，返回查询时最新多数确认版本；删除事件为 `null`。
- `updatedFields`、`removedFields`：更新事件中变更/移除的字段；其他操作为 `null`。
- `timestamp`：优先取 `wallTime`，否则由 `clusterTime` 推导的 UTC 时间。
- `resumeToken`：该事件 `_id._data` 中的 resume token。
- `transactionId`：多文档事务事件的 `lsid` 与 `txnNumber` 组合；非事务事件为 `null`。

与 MySQL 的差异：MongoDB 事件没有原始 SQL 文本，没有更新前文档，也没有按数据库事务边界分组——每条 Change Stream 变更文档作为独立事件投递。

## 7. 查询工具详细说明

四个查询工具均为只读，凭据只来自 `MONGODB_CDC_URI`，实际可见范围仍受 MongoDB 账号权限限制。

### `get_mongodb_collections`

分页列出集合与视图。`collectionNamePrefix` 按字面前缀匹配（`_` 和 `%` 不是通配符）；`collectionNameLike` 使用大小写敏感的 `%`（任意字符）/ `_`（单字符）模式，例如 `%admin%`。两者不能同时使用，且不允许查询 `admin`、`local`、`config` 数据库。

```json
{
  "database": "demo",
  "collectionNameLike": "%order%",
  "limit": 100,
  "offset": 0
}
```

### `get_mongodb_collection_schema`

MongoDB 无固定表结构，因此工具抽样最多 100 个文档，按字段路径（嵌套字段用点号连接）返回出现的 BSON 类型、存在/缺失文档数，并尽量返回服务端估算文档数（视图或某些部署可能为 `null`）。

```json
{
  "database": "demo",
  "collection": "orders"
}
```

### `get_mongodb_collection_data`

按 `_id` 升序分页读取当前文档，返回 `columns`、`documents`、`nextOffset`、`hasMore`。适合查看当前数据作为初始快照，不读取 Change Stream 历史。

```json
{
  "database": "demo",
  "collection": "orders",
  "limit": 100,
  "offset": 0
}
```

### `execute_mongodb_query`

传入 JSON 数组形式的只读聚合管道，支持筛选、排序、分组、`$lookup` 等只读阶段：

```json
{
  "database": "demo",
  "collection": "orders",
  "pipeline": "[{\"$match\":{\"status\":\"paid\"}},{\"$sort\":{\"amount\":-1}},{\"$group\":{\"_id\":\"$customer\",\"total\":{\"$sum\":\"$amount\"}}}]",
  "limit": 100,
  "timeoutSeconds": 30
}
```

安全约束：

- 服务端强制追加 `$limit`（`limit + 1`）、`MaxTime`（`timeoutSeconds`，1～30 秒）并禁用 `AllowDiskUse`。
- 禁止写入或副作用阶段/操作符：`$out`、`$merge`、`$changeStream`、`$where`、`$function`、`$accumulator`、`$eval`、`$mapReduce`、`$currentOp`、`$killOp`、`$planCache*` 及 BSON JavaScript 值。
- `$where` 虽不直接写数据，但会在服务端执行客户端提供的 JavaScript 且无法使用索引，因此按服务端代码执行风险一并拒绝；类似条件建议使用 `$expr` 等声明式聚合表达式。
- 不允许查询 `admin`、`local`、`config` 数据库及 `system.` 集合。

## 8. 常见问题

### 报 MongoDB 未配置

确认 MCP 配置的 `env` 中包含 `MONGODB_CDC_URI`，且格式正确（副本集需带 `replicaSet=<名称>`）。

### 启动监听后报 Standalone 错误

服务启动监听时会执行 `hello` 检测。如果目标是单机 Standalone，会明确提示需要配置 `replication.replSetName` 并执行 `rs.initiate()`。连接串里拼接 `replicaSet=rs0` 不能把单机变成副本集。

### 监听成功但没有事件

按顺序检查：

1. `rs.status()` 是否为 `PRIMARY`。
2. `MONGODB_CDC_URI` 是否带正确的 `replicaSet=<名称>`（分片集群是否指向 `mongos`）。
3. 写入是否发生在监听启动之后。
4. `database`、`collections`、`operations` 是否与实际写入匹配（名称大小写敏感；`replace` 归入 `update`）。
5. 账号是否拥有目标库的 `read` 权限。

### 报权限错误

使用管理员账号为目标库创建只读用户，并把带账号密码的连接串写入 `MONGODB_CDC_URI`，然后重启 MCP Server。

### update 事件的 fullDocument 为 null

`updateLookup` 返回的是查询时最新的多数确认版本。如果文档在事件被处理前紧接着被删除，可能取不到完整文档；此时仍可通过 `updatedFields` / `removedFields` / `documentKey` 了解变更。

### 如何查看错误

这是 `stdio` MCP Server，协议数据使用标准输出，日志使用标准错误。请通过桌面 MCP 客户端的 MCP Server 日志查看连接失败、权限失败等错误，不要把程序当作普通控制台程序直接交互输入。
