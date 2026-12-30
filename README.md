# Database CDC MCP

一个面向桌面 MCP 客户端的本地数据库变化监听服务。它通过 MCP `stdio` 启动，在限定时间内收集目标数据库已提交的 `INSERT`、`UPDATE`、`DELETE` 变化并暂存在内存中，供 MCP 客户端增量拉取；同时提供只读查询工具，用于查看当前数据、结构与临时分析。

支持 **MySQL** 与 **MongoDB** 两种数据源，可单独启用其一，也可在同一个 MCP 服务中同时配置。

## 文档导航

| 文档 | 内容 |
|---|---|
| [docs/mysql.md](docs/mysql.md) | MySQL Binlog 配置、账号授权、MCP 配置、监听流程、查询工具、事件字段与常见问题 |
| [docs/mongodb.md](docs/mongodb.md) | MongoDB 部署模式与副本集配置、Change Streams、MCP 配置、监听与查询工具、事件字段与常见问题 |
| [PLAN.md](PLAN.md) | 项目执行计划与 MVP 边界 |

## 核心能力

| | MySQL | MongoDB |
|---|---|---|
| 数据来源 | Binlog（`ROW` + `FULL`） | Change Streams（基于 oplog） |
| 部署前提 | 开启 Binlog 与复制账号 | 副本集或分片集群（Standalone 不支持） |
| 共享连接 | 所有监听共享一条 Binlog 复制流与一个 `server_id` | 所有监听共享一条部署级 Change Stream 游标 |
| 起始位置 | 启动监听时的 Binlog 末尾 | 创建游标时刻 |
| 分组方式 | 按已提交事务分组，可附带原始 SQL | 按单条变更文档投递，无事务边界与 SQL |
| 监听工具 | 7 个 `*_mysql_watch` 工具 | 7 个 `*_mongodb_watch` 工具 |
| 只读查询工具 | 4 个 `get_mysql_*` / `execute_mysql_query` | 4 个 `get_mongodb_*` / `execute_mongodb_query` |

## 通用边界

- 传输方式是 MCP `stdio`，由桌面 MCP 客户端按需启动本地程序，不要直接双击运行。
- 监听只返回启动之后产生的新变化，不读取历史变更流，也不做初始全量快照；现有数据通过只读查询工具读取。
- 事件只保存在内存，服务重启后不恢复，不提供断点续传。
- 每种数据源同一时间最多运行 32 个逻辑监听会话；单次监听 1～3600 秒（默认 600 秒），默认最多保留 1000 个完整事务/事件，服务级内存保护上限默认 100000。
- 单次读取最多返回 1000 条；查询工具同样限制单次返回行数（1～1000）与执行时长（1～30 秒），并拒绝写入、锁表或服务端代码执行类语法。
- 数据库连接信息与凭据**只通过环境变量提供**，不允许通过 MCP tool 参数传入密码。

## 快速开始

1. 按对应文档准备数据库：MySQL 见 [docs/mysql.md 第 2 节](docs/mysql.md#2-准备-mysql-57)，MongoDB 见 [docs/mongodb.md 第 2 节](docs/mongodb.md#2-准备-mongodb)。
2. 在仓库根目录发布 Windows `win-x64` self-contained 单文件程序（最终用户无需预装 .NET）：

   ```powershell
   dotnet publish src\DatabaseCdcMcp\DatabaseCdcMcp.csproj `
     -c Release `
     -r win-x64 `
     --self-contained true `
     -o artifacts\win-x64
   ```

   确认 `artifacts\win-x64\DatabaseCdcMcp.exe` 存在。

3. 在 MCP 客户端配置中指向该 `.exe`，并按需填写环境变量。两种数据源可以只配一种：

   ```json
   {
     "mcpServers": {
       "database-cdc": {
         "command": "D:\\desktop\\DatabaseCdcMcp\\artifacts\\win-x64\\DatabaseCdcMcp.exe",
         "env": {
           "MYSQL_CDC_HOST": "127.0.0.1",
           "MYSQL_CDC_PORT": "3306",
           "MYSQL_CDC_USER": "cdc_user",
           "MYSQL_CDC_PASSWORD": "replace-with-a-strong-password",
           "MYSQL_CDC_SERVER_ID": "6174",
           "MONGODB_CDC_URI": "mongodb://127.0.0.1:27017/?replicaSet=rs0"
         }
       }
     }
   }
   ```

   在 JSON 中 Windows 反斜杠必须写成 `\\`。修改配置后完全退出并重新打开 MCP 客户端，工具通常在客户端启动时加载。

4. 按 [docs/mysql.md](docs/mysql.md) 或 [docs/mongodb.md](docs/mongodb.md) 中的完整流程启动监听并读取事件。

## 开发与测试

需要 .NET SDK 10，版本见 [global.json](global.json)：

```powershell
dotnet restore src\DatabaseCdcMcp\DatabaseCdcMcp.csproj
dotnet restore tests\DatabaseCdcMcp.Tests\DatabaseCdcMcp.Tests.csproj
dotnet build src\DatabaseCdcMcp\DatabaseCdcMcp.csproj --no-restore
dotnet test tests\DatabaseCdcMcp.Tests\DatabaseCdcMcp.Tests.csproj --no-restore
```
