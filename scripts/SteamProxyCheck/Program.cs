using System;
using System.Threading.Tasks;
using Lively.Common.Helpers.WallpaperEngine;

// End-to-end against the live relay: this is the exact code path the app runs.
internal static class Program
{
    private static async Task Main()
    {
        var withRelay = new[] { "https://steam.kuohu.eu.cc" };
        foreach (var relay in withRelay)
        {
            SteamWebApi.ProxyBase = relay;
            Console.WriteLine("relay = " + relay);

            var byTitle = await SteamWebApi.SearchByTitleAsync(string.Empty, 1, "trend");
            if (byTitle == null)
            {
                Console.WriteLine("  keyless browse: FAILED (returned null)");
            }
            else
            {
                Console.WriteLine("  keyless browse: " + byTitle.Count + " items");
                if (byTitle.Count > 0)
                    Console.WriteLine("    first: " + byTitle[0].Title + " preview=" + byTitle[0].PreviewFile);
            }

            var byText = await SteamWebApi.SearchByTitleAsync("test", 1, "trend");
            Console.WriteLine("  keyless text search: " + (byText == null ? "FAILED" : byText.Count + " items"));

            var details = await SteamWebApi.GetDetailsAsync(new[] { "3798688689" });
            Console.WriteLine("  details: " + details.Count + " resolved");
        }

        Console.WriteLine("--- no relay (direct, expected to fail behind the wall) ---");
        SteamWebApi.ProxyBase = string.Empty;
        var direct = await SteamWebApi.SearchByTitleAsync(string.Empty, 1, "trend");
        Console.WriteLine("  direct: " + (direct == null ? "FAILED as expected" : direct.Count + " items"));
    }
}
