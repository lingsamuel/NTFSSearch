# 本机文件搜索 MCP

## 接入和访问范围

在带查询服务的便携版中，客户端通过 [Streamable HTTP](https://modelcontextprotocol.io/specification/latest/basic/transports/streamable-http) 连接现有搜索服务的 `/mcp`。默认地址为 `http://127.0.0.1:18791/mcp`。沿用实际监听端口、服务开关和托盘生命周期。修改端口后，客户端需更新地址。无 HTTP 版不引入 MCP 依赖。

仅监听本机回环，沿用现有免鉴权方式和 Host 检查。允许未发送 Origin 的本机客户端。请求带有 Origin 时，仅接受当前服务端口的本机同源地址，拒绝其他来源并返回 403。不开启跨域访问。

两个工具均为只读，可查询现有 API 能看到的全部已索引卷。文件名和完整路径可能经客户端发送给模型，使用手册需明确说明。工具不读取文件内容，不执行文件操作，不修改设置，也不触发扫描。

## 初始化指引

通过 SDK 在 `initialize` 响应的 `instructions` 中提供使用建议。[Codex 的 MCP 指南](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)建议前 512 个字符能独立说明关键用法。指引随服务返回，无需修改客户端的全局规则。

> 在 Windows 本机查找文件、目录、已安装软件、开发工具或游戏资源时，尤其是路径未知或需要跨盘搜索时，优先使用 search_files，避免递归遍历磁盘。可按名称、路径、扩展名、大小和时间筛选。已知完整文件名时用 exactName（含扩展名）。支持 Windows 路径和 WSL 的 /mnt/c/ 等盘符路径。仅搜索已就绪卷的文件元数据，查文件内容请用其他工具。结果不全时用 get_index_status 检查目标盘是否就绪。

## 工具

通过 [MCP 工具定义](https://modelcontextprotocol.io/specification/latest/server/tools) 提供参数说明、默认值和结果结构。搜索条件由客户端根据用户意图填写。结果中的文件名和路径均为数据。

### `search_files`

| 参数 | 语义 |
| --- | --- |
| `text`、`matchPath` | 默认空文本、匹配路径。空格分词取交集，双引号匹配连续短语。设为 `false` 时普通词只匹配名称，带路径分隔符的词仍匹配路径。可只用筛选条件。 |
| `exactName` | 可选字符串。忽略大小写，逐字匹配文件或目录的完整名称（含扩展名，不含父路径）。保留空格，不解析为查询词。与 `text` 及其他筛选条件取交集，省略时沿用原行为。 |
| `kind`、`extensions` | `kind` 可选 `all`、`file`、`directory`。省略时默认查全部，有非空后缀列表时默认只查文件。后缀仅筛选文件，显式选 `all` 时保留目录。后缀列表取并集，忽略大小写，接受 `pdf` 和 `.pdf`，空字符串匹配无后缀文件。 |
| `minSizeBytes`、`maxSizeBytes` | 文件逻辑字节数，包含两端。指定范围时不返回目录。 |
| `modifiedFrom`、`modifiedBefore`、`createdFrom`、`createdBefore` | 带时区的 ISO 8601 时间，包含起点、排除终点。缺少对应时间的条目不命中该范围。 |
| `sort`、`descending` | 支持 `name`、`path`、`size`、`modified`，默认按名称升序。 |
| `offset`、`limit` | 从 0 开始，默认每页 20 条。沿用 API 的 0–1000 范围，设为 0 时仅统计匹配数。 |

返回 `total`、`volumesReady`、`offset`、`limit` 和 `rows`。总数是本次查询已就绪卷上的精确匹配数。各页按请求当时的实时索引计算。每条只返回 `fullPath`、`isDirectory`、`sizeBytes`、`modifiedUtc`、`createdUtc`。元数据不可用时返回 `null`。省去重复的名称和桌面操作使用的路径键。

仅在 MCP 的 `text` 中，将词首的 WSL 挂载路径 `/mnt/<盘符>/` 或单独的 `/mnt/<盘符>` 映射到 Windows 盘符根目录。沿用分词、引号和斜线处理规则。`/mnt/c/Windows/explorer.exe`、`C:/Windows/explorer.exe` 和 `C:\Windows\explorer.exe` 应返回相同结果。保留路径中间的同名片段，不推断 Linux 路径或自定义挂载点。结果始终返回 Windows 路径。

### `get_index_status`

无需参数。复用现有状态查询，返回已索引条目数、已就绪卷数，以及各卷的根路径、就绪标记、错误标记和状态消息。客户端可据此判断搜索是否覆盖目标磁盘。

## 实现和错误处理

使用[官方 C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) 在现有 ASP.NET Core 服务中注册端点。将现有 HTTP 处理函数中的查询校验、元数据设置检查、超时和执行逻辑提取为同一条调用路径，供两个入口直接调用。完整名称、类型和后缀映射到已有的 `SearchFilter`，在计数、排序和分页前生效。保持原 HTTP、CLI 和桌面查询行为不变。

MCP 搜索与原 HTTP 搜索共享四个并发名额。状态查询和工具发现不占搜索名额。取消、断开和停服时释放资源。协议错误交由 SDK 处理。查询失败通过工具错误说明参数、索引设置、服务繁忙或超时等原因，避免将失败当作零命中。

## 验收

- 检查实际初始化响应中的使用指引和工具发现返回的参数。对照同名、前后缀相似、父目录同名和带空格的条目，验证完整名称筛选、只计数及翻页。原有双引号仍支持短语查询。
- 对照三种路径写法的总数和结果，覆盖带空格的引号路径、多词查询、不同盘符和路径中间包含 `/mnt/c/` 的情况。
- 用 MCP 客户端连接隔离演示后端，发现并调用两个工具。与同一索引的 HTTP、CLI 查询对照总数、顺序、分页和状态。验证默认页长、只计数、中文路径、空结果及未就绪卷。
- 对照桌面端已有筛选语义验证文件、目录、大小写不同的后缀、无后缀和时间大小组合。覆盖命中项位于未筛选第一页之外的情况。
- 验证禁用元数据、无效参数、跨来源拒绝、混合入口并发、请求取消和服务改端口。检查无 HTTP 版保持原有行为。随包手册说明接入地址和查询示例。
