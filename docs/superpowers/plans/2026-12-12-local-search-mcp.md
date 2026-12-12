# 本机文件搜索 MCP 实施计划

**目标** 让本机客户端通过查询服务的 `/mcp` 发现并调用两个只读工具。

**实现** 在 ASP.NET Core 中接入 C# MCP SDK。HTTP 和 MCP 使用同一个查询执行方法，按搜索占用并发名额。复用现有 Python 隔离后端测试，按以下步骤执行。

- [x] 在 `tests/local-search-api.py` 建立 Streamable HTTP 客户端，发送初始化、工具发现和调用请求。用现有便携版验证查询仍成功、访问 `/mcp` 返回 404。
- [x] 在 `src/NtfsSearch.App/LocalSearchApi.cs` 和 `LocalSearchQueries.cs` 复用查询校验、截止时间和并发控制。保留从读取 HTTP 请求体开始占用名额的行为，并以四个未完成请求验证共享限额和取消。
- [x] 在 `NtfsSearch.App.csproj` 中按查询服务开关引入 SDK。在 `LocalSearchMcp.cs` 注册只读工具并按服务地址检查 Origin。在 `SearchHost.cs` 为状态响应声明明确结构。对照原 API 的有序结果核对类型、后缀、时间、大小、精确计数和分页。
- [x] 同步 `README.md`、`manual/README.md`、`docs/development.md`、第三方声明和版本。用 `scripts/build-windows.ps1` 构建两个配置，使用 `tests/local-search-api.py` 的默认、`--settings` 和 `--without-http` 模式分别验证查询、服务切换和无服务版。
- [x] 核对便携版入口、依赖、手册及版本，检查差异，将设计、实现和验证一起提交。
