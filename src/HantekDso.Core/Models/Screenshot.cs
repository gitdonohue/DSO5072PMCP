using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace HantekDso.Core.Models;

/// <summary>The scope's 800x480 framebuffer, decoded from RGB565 into RGB888.</summary>
public sealed class Screenshot
{
    public const int Width = 800;
    public const int Height = 480;
    public const int Rgb565ByteLength = Width * Height * 2;

    public Screenshot(byte[] rgb, DateTimeOffset? capturedAt = null)
    {
        if (rgb.Length != Width * Height * 3)
        {
            throw new ArgumentException($"Screenshot must contain {Width * Height * 3} RGB bytes.", nameof(rgb));
        }

        Rgb = rgb;
        CapturedAt = capturedAt ?? DateTimeOffset.Now;
    }

    public byte[] Rgb { get; }
    public DateTimeOffset CapturedAt { get; }

    public static Screenshot FromRgb565(ReadOnlySpan<byte> raw, DateTimeOffset? capturedAt = null)
    {
        if (raw.Length < Rgb565ByteLength)
        {
            throw new ArgumentException($"RGB565 framebuffer must be {Rgb565ByteLength} bytes (got {raw.Length}).", nameof(raw));
        }

        byte[] rgb = new byte[Width * Height * 3];
        int destination = 0;
        for (int i = 0; i < Width * Height; i++)
        {
            ushort pixel = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(i * 2, 2));
            int r5 = (pixel >> 11) & 0x1F;
            int g6 = (pixel >> 5) & 0x3F;
            int b5 = pixel & 0x1F;
            rgb[destination++] = (byte)((r5 << 3) | (r5 >> 2));
            rgb[destination++] = (byte)((g6 << 2) | (g6 >> 4));
            rgb[destination++] = (byte)((b5 << 3) | (b5 >> 2));
        }

        return new Screenshot(rgb, capturedAt);
    }

    /// <summary>Encodes the framebuffer as an uncompressed-filter PNG (no external imaging dependency).</summary>
    public byte[] ToPng()
    {
        using MemoryStream png = new(128 * 1024);
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(png, "IHDR", ihdr);

        using MemoryStream scanlines = new(Width * Height * 3 + Height);
        for (int y = 0; y < Height; y++)
        {
            scanlines.WriteByte(0); // filter: None
            scanlines.Write(Rgb, y * Width * 3, Width * 3);
        }

        scanlines.Position = 0;
        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            scanlines.CopyTo(zlib);
        }

        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        byte[] crcInput = new byte[typeBytes.Length + data.Length];
        Buffer.BlockCopy(typeBytes, 0, crcInput, 0, typeBytes.Length);
        Buffer.BlockCopy(data, 0, crcInput, typeBytes.Length, data.Length);
        uint crc = Crc32.Compute(crcInput);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        public static uint Compute(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte value in data)
            {
                crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
            }

            return crc ^ 0xFFFFFFFF;
        }

        private static uint[] BuildTable()
        {
            uint[] table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                }

                table[n] = c;
            }

            return table;
        }
    }
}
