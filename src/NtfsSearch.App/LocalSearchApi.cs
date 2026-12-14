using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NtfsSearch.Core;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;

namespace NtfsSearch.App;

internal sealed class LocalSearchApi(WebApplication application) : IAsyncDisposable
{
    /// <summary>只在桌面后端启动回环监听，所有查询复用同一份已发布索引。</summary>
    internal static async Task<LocalSearchApi> StartAsync(SearchHost host, Uri address)
    {
        // 后端标准输出是桌面 JSON 通道。空宿主也可防止通用 Web 环境变量或配置文件增加监听地址。
        var builder = WebApplication.CreateEmptyBuilder(new() { EnvironmentName = Environments.Production });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, address.Port, listener => listener.Protocols = HttpProtocols.Http1);
            options.Limits.MaxRequestBodySize = 32 * 1024;
            options.Limits.MaxConcurrentConnections = 32;
        });
        builder.Services.AddRouting();
        builder.Services.AddHostFiltering(options => options.AllowedHosts = [address.Host, "localhost"]);
        builder.Services.AddSingleton(host);
        builder.Services.AddSingleton<LocalSearchQueries>();
        // SDK 还会把结构化结果序列化成兼容文本，保留中文路径可减少模型读到的转义字符。
        builder.Services.AddMcpServer(options => options.ServerInstructions = LocalSearchMcp.Instructions)
            .WithHttpTransport().WithTools<LocalSearchMcp>(
                new JsonSerializerOptions(JsonSerializerOptions.Web) { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });

        var app = builder.Build();
        app.UseHostFiltering();
        app.Use(LocalSearchMcp.ValidateOrigin);
        app.MapMcp(LocalSearchMcp.Path);
        app.MapGet(LocalSearchEndpoint.StatusPath, () => Results.Json(host.ReadApiStatus()));
        app.MapPost(LocalSearchEndpoint.SearchPath, SearchAsync);
        try
        {
            await app.StartAsync();
            return new(app);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await using var app = application;
        await app.StopAsync();
    }

    private static async Task<IResult> SearchAsync(LocalSearchQueries queries, HttpRequest request)
    {
        if (!request.HasJsonContentType())
            return Error("查询请求须发送 JSON。", StatusCodes.Status415UnsupportedMediaType);
        try
        {
            var (query, result) = await queries.SearchAsync(
                token => request.ReadFromJsonAsync<LocalSearchRequest>(token), request.HttpContext.RequestAborted);
            return Results.Json(new
            {
                Total = result.TotalCount, query.Offset, query.Limit, result.VolumesReady,
                Rows = result.Rows.Select(row => new
                {
                    row.Name, row.FullPath, row.IsDirectory, SizeBytes = row.Size,
                    PathKey = DesktopFileActions.EncodePath(row.FullPath),
                    ModifiedUtc = LocalSearchQueries.ToUtc(row.ModifiedUtcTicks),
                    CreatedUtc = LocalSearchQueries.ToUtc(row.CreatedUtcTicks)
                })
            });
        }
        catch (JsonException) { return Error("查询 JSON 格式或字段类型无效。"); }
        catch (ArgumentException error) { return Error(error.Message); }
        catch (BadHttpRequestException error) { return Error(error.Message, error.StatusCode); }
        catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
    }

    private static IResult Error(string message, int status = StatusCodes.Status400BadRequest) =>
        Results.Json(new { Error = message }, statusCode: status);
}
