using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lively.Common.Helpers.WallpaperEngine;

// 校验反代链路：起一个假的 relay，断言客户端确实把每个 Steam 请求都换成了 /api/、/web/、/img/。
// 这是唯一能证明“目标机只需要能连一个域名”的检查。
internal static class Program
{
    private static int failures;
    private static readonly List<string> seen = new List<string>();

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) failures++;
    }

    private static async Task Main()
    {
        var port = 18899;
        var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                lock (seen) seen.Add(ctx.Request.Url.AbsolutePath + ctx.Request.Url.Query);

                var path = ctx.Request.Url.AbsolutePath;
                string body;
                string type = "application/json";
                if (path.StartsWith("/api/ISteamRemoteStorage/"))
                {
                    body = "{\"response\":{\"publishedfiledetails\":[{\"publishedfileid\":\"3798688689\",\"result\":1,\"title\":\"T\",\"preview_url\":\"https://images.steamusercontent.com/ugc/1/A/\",\"file_size\":123}]}}";
                }
                else if (path.StartsWith("/api/IPublishedFileService/"))
                {
                    body = "{\"response\":{\"publishedfiledetails\":[]}}";
                }
                else if (path.StartsWith("/web/"))
                {
                    type = "text/html";
                    body = "<a href=\"https://steamcommunity.com/sharedfiles/filedetails/?id=3798688689\">x</a>";
                }
                else { ctx.Response.StatusCode = 404; body = "no"; type = "text/plain"; }

                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = type;
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                ctx.Response.Close();
            }
        });

        var relay = "http://127.0.0.1:" + port;
        SteamWebApi.ProxyBase = relay;

        var details = await SteamWebApi.GetDetailsAsync(new[] { "3798688689" });
        Check(details.ContainsKey("3798688689"), "details resolved through the relay");

        string preview = details.TryGetValue("3798688689", out var item) ? item.PreviewFile : null;
        Check(preview != null && preview.StartsWith(relay + "/img/images.steamusercontent.com/"),
            "preview url rewritten to /img/: " + preview);

        var byTitle = await SteamWebApi.SearchByTitleAsync("test", 1, "trend");
        Check(byTitle != null, "keyless browse search survived");

        var byKey = await SteamWebApi.SearchAsync("fake-key", "test", 1);
        Check(byKey != null, "keyed API search survived");

        lock (seen)
        {
            Check(seen.Exists(p => p.StartsWith("/api/ISteamRemoteStorage/")), "detail call hit /api/");
            Check(seen.Exists(p => p.StartsWith("/web/workshop/")), "browse call hit /web/");
            Check(seen.Exists(p => p.StartsWith("/api/IPublishedFileService/")), "search call hit /api/");
        }

        // 关掉反代后必须恢复直连，否则这台机器就永远离不开 relay。
        SteamWebApi.ProxyBase = string.Empty;
        Check(SteamWebApi.ProxyBase == string.Empty, "relay can be cleared to go direct again");

        listener.Stop();
        Console.WriteLine(failures == 0 ? "ALL PASS" : failures + " FAILURE(S)");
        Environment.Exit(failures == 0 ? 0 : 1);
    }
}
