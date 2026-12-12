using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Lively.Common.Helpers.WallpaperEngine;

// 校验反代链路：假 relay 断言客户端确实把每个 Steam 请求改写到 /api/、/web/、图片主机。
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
                var type = "application/json";
                if (path.StartsWith("/api/ISteamRemoteStorage/"))
                    body = "{\"response\":{\"publishedfiledetails\":[{\"publishedfileid\":\"3798688689\",\"result\":1,\"title\":\"T\",\"preview_url\":\"https://images.steamusercontent.com/ugc/1/A/\",\"file_size\":123}]}}";
                else if (path.StartsWith("/api/IPublishedFileService/"))
                    body = "{\"response\":{\"publishedfiledetails\":[]}}";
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
        var preview = details.TryGetValue("3798688689", out var item) ? item.PreviewFile : null;
        Check(preview != null && preview.StartsWith(relay + "/img/images.steamusercontent.com/"),
            "single-host relay keeps /img/: " + preview);

        Check(await SteamWebApi.SearchByTitleAsync("t", 1, "trend") != null, "keyless browse survived");
        Check(await SteamWebApi.SearchAsync("k", "t", 1) != null, "keyed search survived");

        lock (seen)
        {
            Check(seen.Exists(x => x.StartsWith("/api/ISteamRemoteStorage/")), "details hit /api/");
            Check(seen.Exists(x => x.StartsWith("/web/workshop/")), "browse hit /web/");
            Check(seen.Exists(x => x.StartsWith("/api/IPublishedFileService/")), "search hit /api/");
        }

        // 生产形状：steam. 给 API/网页，steam-image. 给图片。
        SteamWebApi.ProxyBase = "https://steam.kuohu.eu.cc";
        var details2 = await SteamWebApi.GetDetailsAsync(new[] { "3798688689" });
        var preview2 = details2.TryGetValue("3798688689", out var item2) ? item2.PreviewFile : null;
        Check(preview2 != null && preview2.StartsWith("https://steam-image.kuohu.eu.cc/images.steamusercontent.com/"),
            "image host split derives steam-image.: " + preview2);

        SteamWebApi.ProxyBase = string.Empty;
        Check(SteamWebApi.ProxyBase.Length == 0, "relay can be cleared to go direct");

        listener.Stop();
        Console.WriteLine(failures == 0 ? "ALL PASS" : failures + " FAILURE(S)");
        Environment.Exit(failures == 0 ? 0 : 1);
    }
}
