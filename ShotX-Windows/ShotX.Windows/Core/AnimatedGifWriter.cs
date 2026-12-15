using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace ShotX.Windows.Core;

/// <summary>
/// 流式 GIF89a 动图编码器：逐帧直接写入磁盘，包含 NETSCAPE2.0 无限循环块与每帧真实延迟时间（Graphic Control Extension），
/// 解决 WPF GifBitmapEncoder 缺失帧延迟导致播放过快以及长时录制内存暴涨问题。
/// </summary>
public sealed class AnimatedGifWriter : IDisposable
{
    private readonly object _lock = new();
    private readonly FileStream _stream;
    private readonly int _width;
    private readonly int _height;
    private bool _headerWritten;
    private bool _finished;
    private bool _disposed;

    public int FrameCount { get; private set; }

    public AnimatedGifWriter(string outputPath, int width, int height)
    {
        _width = Math.Clamp(width, 1, 65535);
        _height = Math.Clamp(height, 1, 65535);
        _stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
    }

    private void WriteHeaderIfNeeded()
    {
        if (_headerWritten) return;
        _headerWritten = true;

        // 1. GIF89a Header (6 bytes)
        _stream.Write("GIF89a"u8);

        // 2. Logical Screen Descriptor (7 bytes, no global color table; each frame carries its own local color table)
        Span<byte> lsd = stackalloc byte[7];
        lsd[0] = (byte)(_width & 0xFF);
        lsd[1] = (byte)((_width >> 8) & 0xFF);
        lsd[2] = (byte)(_height & 0xFF);
        lsd[3] = (byte)((_height >> 8) & 0xFF);
        lsd[4] = 0x70; // Color resolution = 8 bit, no Global Color Table
        lsd[5] = 0x00;
        lsd[6] = 0x00;
        _stream.Write(lsd);

        // 3. NETSCAPE2.0 Application Extension (infinite loop)
        ReadOnlySpan<byte> netscape =
        [
            0x21, 0xFF, 0x0B,
            (byte)'N', (byte)'E', (byte)'T', (byte)'S', (byte)'C', (byte)'A', (byte)'P', (byte)'E',
            (byte)'2', (byte)'.', (byte)'0',
            0x03, 0x01, 0x00, 0x00, 0x00
        ];
        _stream.Write(netscape);
    }

    /// <summary>
    /// 写入单帧并附带真实延迟毫秒数（自动折算为 GIF 10ms 厘秒单位）。
    /// </summary>
    public void WriteFrame(Bitmap frame, int delayMs)
    {
        lock (_lock)
        {
            if (_disposed || _finished) return;
            WriteHeaderIfNeeded();

            // 用单帧 GDI+ GIF 编码完成 256 色量化与 LZW 压缩（完全线程安全，不依赖 WPF STA），随后提取图像数据并附加真实延迟
            using var ms = new MemoryStream();
            frame.Save(ms, ImageFormat.Gif);

            byte[] gif = ms.ToArray();
            if (gif.Length < 20) return;

            byte globalPacked = gif[10];
            bool hasGlobalTable = (globalPacked & 0x80) != 0;
            int globalTableSize = hasGlobalTable ? 3 * (1 << ((globalPacked & 0x07) + 1)) : 0;
            int pos = 13 + globalTableSize;

            // 跳过扩展块找到 Image Descriptor (0x2C)
            while (pos < gif.Length)
            {
                byte marker = gif[pos];
                if (marker == 0x2C) break;
                if (marker == 0x21)
                {
                    pos += 2; // 0x21 + label
                    while (pos < gif.Length && gif[pos] != 0)
                    {
                        pos += 1 + gif[pos];
                    }
                    pos++; // block terminator 0x00
                }
                else
                {
                    return;
                }
            }

            if (pos + 10 >= gif.Length || gif[pos] != 0x2C) return;

            // 写入 Graphic Control Extension (包含每帧真实延迟)
            ushort delayCs = (ushort)Math.Clamp((int)Math.Round(delayMs / 10.0), 2, 65535);
            Span<byte> gce =
            [
                0x21, 0xF9, 0x04,
                0x04, // Disposal method = do not dispose
                (byte)(delayCs & 0xFF),
                (byte)((delayCs >> 8) & 0xFF),
                0x00,
                0x00
            ];
            _stream.Write(gce);

            // Image Descriptor (10 bytes)
            byte imgPacked = gif[pos + 9];
            bool hasLocalTable = (imgPacked & 0x80) != 0;
            int localTableSize = hasLocalTable ? 3 * (1 << ((imgPacked & 0x07) + 1)) : 0;

            if (!hasLocalTable && hasGlobalTable)
            {
                // 把该帧专属的 Global Color Table 提升为 Local Color Table，确保帧间色彩互不干扰
                byte patchedPacked = (byte)((imgPacked & 0x78) | 0x80 | (globalPacked & 0x07));
                _stream.Write(gif, pos, 9);
                _stream.WriteByte(patchedPacked);
                _stream.Write(gif, 13, globalTableSize);
                pos += 10;
            }
            else
            {
                _stream.Write(gif, pos, 10 + localTableSize);
                pos += 10 + localTableSize;
            }

            // 写入 LZW Minimum Code Size + 所有图像数据子块直到 0x00 结束符
            if (pos >= gif.Length) return;
            int dataStart = pos;
            pos++; // LZW min code size
            while (pos < gif.Length && gif[pos] != 0)
            {
                pos += 1 + gif[pos];
            }
            if (pos >= gif.Length) return;
            pos++; // include 0x00 terminator

            _stream.Write(gif, dataStart, pos - dataStart);
            FrameCount++;
        }
    }

    public void Complete()
    {
        lock (_lock)
        {
            if (_disposed || _finished) return;
            _finished = true;
            if (_headerWritten)
            {
                _stream.WriteByte(0x3B); // GIF Trailer
                _stream.Flush();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (!_finished) Complete();
            _disposed = true;
            _stream.Dispose();
        }
    }
}
