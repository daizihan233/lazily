using System;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Wallpaper Engine .tex container helpers for the special case where a
    /// "texture" actually carries an embedded video file.
    /// </summary>
    public static class TexVideo
    {
        /// <summary>Fixed header size of the embedded-video tex layout.</summary>
        public const int HeaderSize = 87;

        private const int PayloadLengthOffset = 83;
        private const int WidthOffset = 67;
        private const int HeightOffset = 71;
        private const int CompressedLengthOffset = 79;

        /// <summary>
        /// True when the tex payload starts with an ISO-BMFF box ("ftyp").
        /// Do not test the format field alone: small icon textures share the same value.
        /// </summary>
        public static bool IsVideoTex(byte[] tex)
        {
            if (tex == null || tex.Length < HeaderSize + 8)
                return false;
            if (!Match(tex, 0, "TEXV0005"))
                return false;
            if (!Match(tex, 46, "TEXB0003"))
                return false;
            if (!Match(tex, HeaderSize + 4, "ftyp"))
                return false;
            var length = BitConverter.ToUInt32(tex, PayloadLengthOffset);
            return length > 8 && HeaderSize + (long)length <= tex.Length;
        }

        public static byte[] ExtractVideo(byte[] tex)
        {
            var length = (int)BitConverter.ToUInt32(tex, PayloadLengthOffset);
            var video = new byte[length];
            Buffer.BlockCopy(tex, HeaderSize, video, 0, length);
            return video;
        }

        /// <summary>
        /// Re-pack a tex with a new video payload, updating dimensions and length fields.
        /// </summary>
        public static byte[] Rebuild(byte[] original, byte[] video, int width, int height)
        {
            var result = new byte[HeaderSize + video.Length];
            Buffer.BlockCopy(original, 0, result, 0, Math.Min(HeaderSize, original.Length));
            WriteUInt32(result, WidthOffset, (uint)width);
            WriteUInt32(result, HeightOffset, (uint)height);
            WriteUInt32(result, CompressedLengthOffset, 0);
            WriteUInt32(result, PayloadLengthOffset, (uint)video.Length);
            Buffer.BlockCopy(video, 0, result, HeaderSize, video.Length);
            return result;
        }

        private static bool Match(byte[] data, int offset, string ascii)
        {
            if (offset + ascii.Length > data.Length)
                return false;
            for (int i = 0; i < ascii.Length; i++)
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
