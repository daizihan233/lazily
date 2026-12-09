using System;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Wallpaper Engine .tex container helpers for the special case where a
    /// "texture" actually carries an embedded video file.
    ///
    /// The B block has more than one layout in the wild: scene packages ship TEXB0003
    /// (87 byte header) and TEXB0004 (91 byte header). Hardcoding either one silently
    /// fails to detect the other, which is what made whole packages import untranscoded.
    /// The header width is therefore derived from where the embedded MP4 box starts: the
    /// video always begins with a 4 byte big-endian box size followed by "ftyp".
    /// </summary>
    public static class TexVideo
    {
        /// <summary>Smallest sane header: everything before the MP4 box.</summary>
        private const int MinHeaderSize = 40;

        /// <summary>Offsets of the fields a caller may need, all relative to the derived header size.</summary>
        private const int PayloadLengthBackOffset = 4;
        private const int WidthBackOffset = 20;
        private const int HeightBackOffset = 16;
        private const int CompressedLengthBackOffset = 8;

        /// <summary>
        /// True when the tex payload starts with an ISO-BMFF box ("ftyp").
        /// Do not test the format field alone: small icon textures share the same value.
        /// </summary>
        public static bool IsVideoTex(byte[] tex) => TryGetHeaderSize(tex, out _);

        public static byte[] ExtractVideo(byte[] tex)
        {
            if (!TryGetHeaderSize(tex, out var headerSize))
                throw new InvalidOperationException("Not an embedded-video tex.");
            var length = (int)BitConverter.ToUInt32(tex, headerSize - PayloadLengthBackOffset);
            var video = new byte[length];
            Buffer.BlockCopy(tex, headerSize, video, 0, length);
            return video;
        }

        /// <summary>
        /// Re-pack a tex with a new video payload, updating dimensions and length fields.
        /// The original header is preserved byte for byte so whatever version it is keeps
        /// its own field layout; only the fields below are rewritten.
        /// </summary>
        public static byte[] Rebuild(byte[] original, byte[] video, int width, int height)
        {
            if (!TryGetHeaderSize(original, out var headerSize))
                throw new InvalidOperationException("Not an embedded-video tex.");
            var result = new byte[headerSize + video.Length];
            Buffer.BlockCopy(original, 0, result, 0, Math.Min(headerSize, original.Length));
            WriteUInt32(result, headerSize - WidthBackOffset, (uint)width);
            WriteUInt32(result, headerSize - HeightBackOffset, (uint)height);
            WriteUInt32(result, headerSize - CompressedLengthBackOffset, 0);
            WriteUInt32(result, headerSize - PayloadLengthBackOffset, (uint)video.Length);
            Buffer.BlockCopy(video, 0, result, headerSize, video.Length);
            return result;
        }

        /// <summary>
        /// Derives the header width by locating the embedded MP4 "ftyp" box. Returns false for
        /// ordinary textures, which have no MP4 payload at all.
        /// </summary>
        private static bool TryGetHeaderSize(byte[] tex, out int headerSize)
        {
            headerSize = 0;
            if (tex == null || tex.Length < MinHeaderSize + 8)
                return false;
            // Containers outside the TEXV/TEXB family are never embedded video.
            if (!Match(tex, 0, "TEXV"))
                return false;
            if (!Match(tex, 46, "TEXB"))
                return false;

            // The MP4 box size sits 4 bytes before "ftyp" and is big-endian, so scan for the
            // tag itself rather than trusting one fixed offset.
            var ftyp = IndexOf(tex, "ftyp", MinHeaderSize - 4, Math.Min(tex.Length, 256));
            if (ftyp < MinHeaderSize)
                return false;
            var size = ftyp - 4;
            if (size + 8 > tex.Length)
                return false;

            var length = BitConverter.ToUInt32(tex, size - PayloadLengthBackOffset);
            // A sane payload must fit in the entry; anything else is a coincidental "ftyp".
            if (length <= 8 || size + (long)length > tex.Length)
                return false;

            headerSize = size;
            return true;
        }

        private static int IndexOf(byte[] data, string ascii, int start, int end)
        {
            var last = Math.Min(end, data.Length) - ascii.Length;
            for (var i = Math.Max(0, start); i <= last; i++)
            {
                if (Match(data, i, ascii))
                    return i;
            }
            return -1;
        }

        private static bool Match(byte[] data, int offset, string ascii)
        {
            if (offset < 0 || offset + ascii.Length > data.Length)
                return false;
            for (var i = 0; i < ascii.Length; i++)
                if (data[offset + i] != ascii[i])
                    return false;
            return true;
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }
    }
}