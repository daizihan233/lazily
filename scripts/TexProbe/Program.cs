using System;
using System.IO;
using Lively.Common.Helpers.WallpaperEngine;

// Counts video textures inside a Wallpaper Engine scene.pkg. Used to prove that
// transcoding actually engages for a given package: if this number is 0 the
// importer copies the package verbatim, which is the bug this tool exists to catch.
class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("usage: TexProbe <scene.pkg>");
            return 2;
        }
        var path = args[0];
        var pkg = PkgArchive.Read(path);
        int total = 0, video = 0;
        long videoBytes = 0;
        foreach (var entry in pkg.Entries)
        {
            if (!entry.Name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                continue;
            total++;
            if (TexVideo.IsVideoTex(entry.Data))
            {
                video++;
                videoBytes += entry.Data.LongLength;
            }
        }
        Console.WriteLine("pkg=" + Path.GetFileName(path));
        Console.WriteLine("version=" + pkg.Version);
        Console.WriteLine("tex_total=" + total);
        Console.WriteLine("tex_video=" + video);
        Console.WriteLine("video_bytes=" + videoBytes);
        return video > 0 ? 0 : 1;
    }
}