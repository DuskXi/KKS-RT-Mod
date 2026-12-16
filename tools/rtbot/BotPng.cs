// KKS RT render bot 0.7.0: PNG files written off the main thread. A 4K shot stalled the game about 2 s (the read-back and
// Unity's EncodeToPNG, which only runs on the main thread), and the next frame jumped 0.33 s of game time (a liquid moved on
// unseen). Now the picture comes back from the GPU asynchronously and is encoded here, on a worker thread: 8-bit RGB, each
// row with the Sub filter, deflated (zlib wrapper: header, raw deflate, Adler-32), the chunks' CRC-32.
using System;
using System.IO;
using System.IO.Compression;

namespace KKSRtBot
{
    internal static class BotPng
    {
        private static readonly uint[] CrcTable = MakeCrcTable();

        // rgba: 4 bytes a pixel, rows from the bottom (Texture2D's order); flip: rows from the top instead
        public static byte[] Encode(byte[] rgba, int width, int height, bool flip)
        {
            int stride = 1 + width * 3;
            var raw = new byte[height * stride];
            for (int r = 0; r < height; r++)
            {
                int src = flip ? r : height - 1 - r; // PNG's first row is the top
                int o = r * stride, s = src * width * 4;
                raw[o] = 1; // Sub: each byte less the one of the pixel to its left
                for (int x = 0; x < width; x++)
                    for (int c = 0; c < 3; c++)
                    {
                        byte v = rgba[s + x * 4 + c];
                        byte left = x > 0 ? rgba[s + (x - 1) * 4 + c] : (byte)0;
                        raw[o + 1 + x * 3 + c] = (byte)(v - left);
                    }
            }
            byte[] deflated;
            using (var buffer = new MemoryStream())
            {
                using (var deflate = new DeflateStream(buffer, CompressionLevel.Fastest, true))
                    deflate.Write(raw, 0, raw.Length);
                deflated = buffer.ToArray();
            }
            uint adler = Adler32(raw);
            var zlib = new byte[2 + deflated.Length + 4];
            zlib[0] = 0x78;
            zlib[1] = 0x01;
            Buffer.BlockCopy(deflated, 0, zlib, 2, deflated.Length);
            WriteBig(zlib, zlib.Length - 4, adler);
            using (var png = new MemoryStream())
            {
                png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                var header = new byte[13];
                WriteBig(header, 0, (uint)width);
                WriteBig(header, 4, (uint)height);
                header[8] = 8; // bits a channel
                header[9] = 2; // RGB
                Chunk(png, "IHDR", header);
                Chunk(png, "IDAT", zlib);
                Chunk(png, "IEND", new byte[0]);
                return png.ToArray();
            }
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var length = new byte[4];
            WriteBig(length, 0, (uint)data.Length);
            s.Write(length, 0, 4);
            byte[] name = { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
            s.Write(name, 0, 4);
            s.Write(data, 0, data.Length);
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in name)
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            foreach (byte b in data)
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            var tail = new byte[4];
            WriteBig(tail, 0, crc ^ 0xFFFFFFFFu);
            s.Write(tail, 0, 4);
        }

        private static uint Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            int i = 0;
            while (i < data.Length)
            {
                int n = Math.Min(5552, data.Length - i);
                for (int k = 0; k < n; k++)
                {
                    a += data[i++];
                    b += a;
                }
                a %= 65521;
                b %= 65521;
            }
            return (b << 16) | a;
        }

        private static void WriteBig(byte[] to, int at, uint v)
        {
            to[at] = (byte)(v >> 24);
            to[at + 1] = (byte)(v >> 16);
            to[at + 2] = (byte)(v >> 8);
            to[at + 3] = (byte)v;
        }

        private static uint[] MakeCrcTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }
    }
}
