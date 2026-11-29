# database_cdc MCP Server 缺陷报告

| 项 | 内容 |
|---|---|
| 报告日期 | 2026-11-19 |
| 报告人 | 研发（机构学习机配置联调） |
| 涉及组件 | MCP Server：`database_cdc` |
| 严重级别 | **高**（6 个工具中 4 个不可用，核心的 binlog 事件读取完全失效） |
| 状态 | **已修复并验证**（2026-11-19 11:50，服务端重新加载后 4 个工具全部恢复） |

---

## 一、结论

`database_cdc` 的 **`outputSchema` 与运行时序列化行为不一致**，导致客户端（MCP SDK）对 `structuredContent` 做严格校验时直接拒绝响应，报 `-32602`。

- 触发条件：**任意返回体中出现值为 `null` 的字段**（服务端把该字段序列化时省略，而 `outputSchema` 又把它列为 `required`）。
- 影响：不是偶发，是**必现**；一次普通的 `INSERT` 就能让 `get_mysql_watch_events` 失败。
- 服务本身是健康的：连接、权限、binlog 解析均正常（`start_mysql_watch`、`get_mysql_table_data` 工作正常）。

---

## 二、工具可用性矩阵

| 工具 | 状态 | 失败原因（原文） |
|---|---|---|
| `start_mysql_watch` | ✅ 可用 | — |
| `get_mysql_table_data` | ✅ 可用 | — |
| `get_mysql_tables` | ❌ 不可用 | `data must have required property 'tableNamePrefix'`、`... 'tableNameLike'` |
| `get_mysql_table_schema` | ❌ 不可用 | `data/columns/0 must have required property 'defaultValue'`（每一列重复） |
| `get_mysql_watch_events` | ❌ 不可用 | `data/transactions/0 must have required property 'gtid'`、`data/transactions/0/changes/0 must have required property 'before'`、`... 'gtid'` |
| `stop_mysql_watch` | ❌ 不可用 | `data must have required property 'error'` |

统一错误前缀：

```
MCP error -32602: Structured content does not match the tool's output schema
```

---

## 三、复现步骤

环境：`ylc_dev`（MySQL），客户端为支持 `outputSchema` 严格校验的 MCP SDK。

### 3.1 `get_mysql_watch_events`（最关键）

```
1. start_mysql_watch(database = "ylc_dev", tables = ["organization_pad_config"])
   → 成功，返回 watchId
2. 通过业务接口或手工 INSERT 一行
3. get_mysql_watch_events(watchId = <上一步返回值>)
   → -32602（INSERT 事件没有 before 镜像）
```

### 3.2 `get_mysql_tables`

```
get_mysql_tables(database = "ylc_dev")
→ -32602（未传 tableNameLike / tableNamePrefix，响应中该键被省略）
```

补充验证：显式传 `tableNamePrefix: null, tableNameLike: null` 仍然报同样的错——说明**不是入参问题**，是响应里这两个键被丢弃。

### 3.3 `get_mysql_table_schema`

```
get_mysql_table_schema(database = "ylc_dev", table = "organization_pad_config")
→ -32602（多数列没有默认值，defaultValue 为 null 被省略）
```

### 3.4 `stop_mysql_watch`

```
stop_mysql_watch(watchId = <有效 id>)
→ -32602（正常停止时 error 为 null 被省略）
```

> 副作用：监听无法主动停止，只能等 `durationSeconds` 到期（默认 600s）自动过期，期间持续占用 binlog 连接。

---

## 四、根因分析

三个现象指向同一个契约问题：

```
outputSchema 声明：  { "required": ["tableNameLike", "tableNamePrefix", ...] }
运行时序列化：      值为 null 的字段不写入 JSON
             ↓
客户端校验：        required 字段缺失 → -32602
```

`.NET` 中 `System.Text.Json` 的默认行为是 `DefaultIgnoreCondition = WhenWritingNull`，字段为 `null` 时整个键被丢弃；而 `outputSchema` 大概率是手写的、按"字段总是存在"的假设声明了 `required`。

四类字段在业务上**天然可空**，把它们标成必填本身就不成立：

| 字段 | 为什么可空 |
|---|---|
| `tableNamePrefix` / `tableNameLike` | 都是可选过滤条件，不传即 `null` |
| `columns[].defaultValue` | 列没有默认值时就是 `null`（如 `VARCHAR` 无默认） |
| `changes[].before` | `INSERT` 没有前镜像 |
| `changes[].after` | `DELETE` 没有后镜像 |
| `transactions[].gtid` | 非 GTID 模式下为空 |
| `error` | 正常停止时为 `null` |

---

## 五、影响评估

### 5.1 对本次工作（机构学习机配置联调）的影响

| 需要的核对能力 | 是否具备 | 替代手段 |
|---|---|---|
| 调用前后表数据对比 | ✅ | `get_mysql_table_data` 全表快照 |
| **哪个事务改了哪一行** | ❌ | 无，binlog 事件读不出来 |
| 表结构（NOT NULL / 默认值 / 注释） | ❌ | 只能看 `columns` 数组的列名，看不到约束 |
| 按条件查行（如按 `org_id`） | ❌ | `table_data` 不支持 where，只能全表翻页 |
| 主动停止监听 | ❌ | 等自动过期 |

实际后果：本次排查 `pad_config` 插入失败（`Field 'update_user_id' doesn't have a default value`）时，**MCP 帮不上忙**——`get_mysql_table_schema` 报错看不到列约束，`get_mysql_watch_events` 看不到失败的写入，最终是靠应用日志 `/e/logs/log_error.log` 里的 `SQLException` 才定位的。

### 5.2 对后续工作的影响

任何"改完接口核对数据库"的任务都会退化成"前后快照对比"，只能验证终态、验证不了过程；数据量一大（`organization_pad_config` 上万行后）连快照对比都不可行。

---

## 六、修复建议

### 6.1 方案 A（推荐）：修正 outputSchema + 保留 null

1. **可空字段从 `required` 移除**，并声明可空：

```jsonc
{
  "tableNameLike": { "type": ["string", "null"] },   // JSON Schema 2020-12
  // OpenAPI 3.0 风格则写： { "type": "string", "nullable": true }
}
```

2. **序列化不要丢弃 null**：

```csharp
var options = new JsonSerializerOptions
{
    DefaultIgnoreCondition = JsonIgnoreCondition.Never   // 关键
};
```

3. **`before` / `after` 按操作类型区分必填**：`insert` 无 `before`、`delete` 无 `after`，统一标成可选。

### 6.2 方案 B（最快）：不声明 outputSchema

不返回 `structuredContent`，只返回 text content（JSON 字符串）。客户端不会做 schema 校验，改动量最小，代价是失去了结构化返回的机器可读性。

### 6.3 方案 C（产品补强，建议同期）

- 增加 `execute_query` / `execute_readonly_sql` 工具（只读、限行数、限超时），否则"按条件查行"这个需求永远无解；
- `get_mysql_table_data` 支持 `where`（或至少支持按主键区间）、`orderBy`；
- `stop_mysql_watch` 修好后，建议支持"列出当前监听"（watch 数量上限 32，现在无法感知占用）。

---

## 七、验收标准

修复后应满足：

1. 无参数调用 `get_mysql_tables` 返回 200，`tableNamePrefix` / `tableNameLike` 为 `null` 不报错；
2. `get_mysql_table_schema` 对含 `NULL` 默认值的表正常返回；
3. 执行一次 `INSERT` 后 `get_mysql_watch_events` 能返回该事务，且 `before` 字段允许缺失；
4. `stop_mysql_watch` 能正常停止并返回（`error` 为 null 不报错）；
5. 六个工具全部可用，`start → 变更 → events → stop` 闭环跑通。

---

## 八、附：本次采集到的原始错误

```
[MCP] Failed to callTool "get_mysql_tables" from server "database_cdc":
  MCP error -32602: Structured content does not match the tool's output schema:
  data must have required property 'tableNamePrefix', data must have required property 'tableNameLike'

[MCP] Failed to callTool "get_mysql_table_schema" from server "database_cdc":
  MCP error -32602: Structured content does not match the tool's output schema:
  data/columns/0 must have required property 'defaultValue', data/columns/1 ...(逐列)

[MCP] Failed to callTool "get_mysql_watch_events" from server "database_cdc":
  MCP error -32602: Structured content does not match the tool's output schema:
  data/transactions/0 must have required property 'gtid',
  data/transactions/0/changes/0 must have required property 'before',
  data/transactions/0/changes/0 must have required property 'gtid'

[MCP] Failed to callTool "stop_mysql_watch" from server "database_cdc":
  MCP error -32602: Structured content does not match the tool's output schema:
  data must have required property 'error'
```

---

## 九、修复验证（2026-11-19 11:50）

服务端重新加载后逐个复测，4 个此前失败的工具全部恢复正常：

| 工具 | 验证结果 |
|---|---|
| `get_mysql_tables` | ✅ 返回 `tableNamePrefix: null`、`tableNameLike: null` 与 `tables[]`，不再报 required 缺失 |
| `get_mysql_table_schema` | ✅ 返回 15 列完整定义，`defaultValue` 为 null 时正常输出 |
| `get_mysql_watch_events` | ✅ 捕获到一次 `add` 产生的 1 个事务、2 条变更，`before: null`、`gtid: null` 均被接受 |
| `stop_mysql_watch` | ✅ 返回 `state: stopped`、`finishReason: stopped_by_user`、`error: null` |

修复方式与建议一致：**可空字段不再被当作 required，且 null 值被完整序列化**。

### 9.1 验证时顺带确认的库状态

```sql
-- organization_pad_config 的实际列定义（get_mysql_table_schema 直接读出）
input_user_id   bigint  NOT NULL  DEFAULT NULL   -- 印证 1364 根因：非空且无默认值
update_user_id  bigint  NOT NULL  DEFAULT NULL   -- 同上
enabled         tinyint NULL      -- 注释已是"1=当前使用；0=明确不使用（仅授权行）；NULL=未选择"
```

- `enabled` 注释已更新 → `V20261121` 已执行；
- `input_user_id` / `update_user_id` 仍为 `DEFAULT NULL` → **`V20261122`（补 `DEFAULT 0`）尚未执行**。

### 9.2 现有能力缺口（未随本次修复解决）

`get_mysql_table_data` 仍不支持 `where` / `orderBy`，只能按 `offset+limit` 全表翻页。核对"某机构某配置的行"在表数据量大时依然低效，建议后续增加只读查询工具或过滤参数。
