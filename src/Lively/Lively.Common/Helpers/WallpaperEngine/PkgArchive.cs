using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Minimal reader/writer for Wallpaper Engine "PKGV" scene packages.
    /// Layout: u32 versionLength, version string, u32 entryCount,
    /// then entryCount * ( u32 nameLength, name, u32 offset, u32 size ),
    /// payload area follows, offsets relative to payload start.
    /// </summary>
    public sealed class PkgArchive
    {
        public string Version { get; private set; }
        public IReadOnlyList<PkgEntry> Entries => entries;
        private readonly List<PkgEntry> entries = new List<PkgEntry>();

        public sealed class PkgEntry
        {
            public string Name;
            public byte[] Data;
        }

        public static PkgArchive Read(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                throw new FileNotFoundException("scene.pkg not found", path);
            if (info.Length > int.MaxValue)
                throw new NotSupportedException("Package larger than 2GB is not supported.");

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(fs))
            {
                var verdict = reader.ReadUInt32();
                if (verdict > 64)
                    throw new InvalidDataException("Not a PKGV archive (bad version length).");
                var version = Encoding.UTF8.GetString(reader.ReadBytes((int)verdict));
                if (!version.StartsWith("PKGV", StringComparison.Ordinal))
                    throw new InvalidDataException("Not a PKGV archive: " + version);

                var count = reader.ReadUInt32();
                var table = new List<(string Name, uint Offset, uint Size)>();
                for (uint i = 0; i < count; i++)
                {
                    var nameLength = reader.ReadUInt32();
                    var name = Encoding.UTF8.GetString(reader.ReadBytes((int)nameLength));
                    var offset = reader.ReadUInt32();
                    var size = reader.ReadUInt32();
                    table.Add((name, offset, size));
                }

                var payloadStart = fs.Position;
                var archive = new PkgArchive { Version = version };
                foreach (var item in table)
                {
                    fs.Position = payloadStart + item.Offset;
                    archive.entries.Add(new PkgEntry { Name = item.Name, Data = reader.ReadBytes((int)item.Size) });
                }
                return archive;
            }
        }

        public static void Write(string path, string version, IEnumerable<PkgEntry> items)
        {
            var list = new List<PkgEntry>(items);
            var nameBytes = new List<byte[]>(list.Count);
            var table = new MemoryStream();
            var tw = new BinaryWriter(table);
            uint offset = 0;
            foreach (var item in list)
            {
                var nb = Encoding.UTF8.GetBytes(item.Name);
                nameBytes.Add(nb);
                tw.Write((uint)nb.Length);
                tw.Write(nb);
                tw.Write(offset);
                tw.Write((uint)item.Data.Length);
                offset += (uint)item.Data.Length;
            }
            tw.Flush();

            var verBytes = Encoding.UTF8.GetBytes(version);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((uint)verBytes.Length);
                bw.Write(verBytes);
                bw.Write((uint)list.Count);
                bw.Write(table.ToArray());
                foreach (var item in list)
                    bw.Write(item.Data);
            }
        }

        public PkgEntry Find(string name)
        {
            for (int i = 0; i < entries.Count; i++)
                if (string.Equals(entries[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return entries[i];
            return null;
        }
    }
}
