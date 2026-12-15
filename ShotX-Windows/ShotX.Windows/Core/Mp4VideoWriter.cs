using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace ShotX.Windows.Core;

/// <summary>
/// 基于 Windows 原生 Media Foundation (IMFSinkWriter) 的实时 H.264 MP4 流式视频编码器。
/// 零第三方依赖、硬件加速、逐帧流式写盘（恒定低内存）、支持任意录制时长并严格保持真实时间轴。
/// </summary>
public sealed class Mp4VideoWriter : IDisposable
{
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");

    private const uint MF_VERSION = 0x00020070;

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL,
        IntPtr pByteStream,
        IMFAttributes? pAttributes,
        out IMFSinkWriter ppSinkWriter);

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown();
        void SetItem(); void DeleteItem(); void DeleteAllItems();
        [PreserveSig] int SetUINT32([In] ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64([In] ref Guid guidKey, ulong unValue);
        void SetDouble();
        [PreserveSig] int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        void SetString(); void SetBlob(); void SetUnknown();
        void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        new void GetItem(); new void GetItemType(); new void CompareItem(); new void Compare();
        new void GetUINT32(); new void GetUINT64(); new void GetDouble(); new void GetGUID();
        new void GetStringLength(); new void GetString(); new void GetAllocatedString();
        new void GetBlobSize(); new void GetBlob(); new void GetAllocatedBlob(); new void GetUnknown();
        new void SetItem(); new void DeleteItem(); new void DeleteAllItems();
        [PreserveSig] new int SetUINT32([In] ref Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64([In] ref Guid guidKey, ulong unValue);
        new void SetDouble();
        [PreserveSig] new int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new void SetString(); new void SetBlob(); new void SetUnknown();
        new void LockStore(); new void UnlockStore(); new void GetCount(); new void GetItemByIndex(); new void CopyAllItems();
        void GetMajorType(); void IsCompressedFormat(); void IsEqual(); void GetRepresentation(); void FreeRepresentation();
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        new void GetItem(); new void GetItemType(); new void CompareItem(); new void Compare();
        new void GetUINT32(); new void GetUINT64(); new void GetDouble(); new void GetGUID();
        new void GetStringLength(); new void GetString(); new void GetAllocatedString();
        new void GetBlobSize(); new void GetBlob(); new void GetAllocatedBlob(); new void GetUnknown();
        new void SetItem(); new void DeleteItem(); new void DeleteAllItems();
        [PreserveSig] new int SetUINT32([In] ref Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64([In] ref Guid guidKey, ulong unValue);
        new void SetDouble();
        [PreserveSig] new int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new void SetString(); new void SetBlob(); new void SetUnknown();
        new void LockStore(); new void UnlockStore(); new void GetCount(); new void GetItemByIndex(); new void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags();
        void GetSampleTime();
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        void GetSampleDuration();
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount(); void GetBufferByIndex(); void ConvertToContiguousBuffer();
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        void RemoveBufferByIndex(); void RemoveAllBuffers(); void GetTotalLength(); void CopyToBuffer();
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        void PlaceMarker(); void NotifyEndOfSegment(); void Flush();
        [PreserveSig] int Finalize();
        void GetServiceForStream(); void GetStatistics();
    }

    private readonly object _lock = new();
    private readonly int _width;
    private readonly int _height;
    private IMFSinkWriter? _writer;
    private uint _videoStreamIndex;
    private bool _mfStarted;
    private bool _finalized;
    private bool _disposed;

    public int FrameCount { get; private set; }

    public Mp4VideoWriter(string outputPath, int width, int height, int targetFps = 20)
    {
        // H.264 编码器要求宽高均为偶数且至少 16x16
        _width = Math.Max(16, width & ~1);
        _height = Math.Max(16, height & ~1);
        int fps = Math.Clamp(targetFps, 5, 60);

        CheckHr(MFStartup(MF_VERSION, 0), "MFStartup");
        _mfStarted = true;

        try
        {
            if (!TryInitializeWriter(outputPath, fps, enableHardware: true))
            {
                if (!TryInitializeWriter(outputPath, fps, enableHardware: false))
                {
                    throw new InvalidOperationException("无法初始化 Windows Media Foundation H.264 编码器。");
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private bool TryInitializeWriter(string outputPath, int fps, bool enableHardware)
    {
        IMFAttributes? attrs = null;
        IMFMediaType? outType = null;
        IMFMediaType? inType = null;
        IMFSinkWriter? writer = null;

        try
        {
            if (MFCreateAttributes(out attrs, 1) >= 0 && attrs != null)
            {
                Guid gHw = MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
                attrs.SetUINT32(ref gHw, enableHardware ? 1u : 0u);
            }

            if (MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, attrs, out writer) < 0 || writer == null)
            {
                return false;
            }

            if (MFCreateMediaType(out outType) < 0 || outType == null) return false;
            Guid kMajor = MF_MT_MAJOR_TYPE, vVideo = MFMediaType_Video;
            Guid kSub = MF_MT_SUBTYPE, vH264 = MFVideoFormat_H264;
            Guid kBitrate = MF_MT_AVG_BITRATE, kInterlace = MF_MT_INTERLACE_MODE;
            Guid kSize = MF_MT_FRAME_SIZE, kRate = MF_MT_FRAME_RATE, kPar = MF_MT_PIXEL_ASPECT_RATIO;

            uint bitrate = (uint)Math.Clamp((long)_width * _height * 5L, 1_500_000L, 12_000_000L);
            if (outType.SetGUID(ref kMajor, ref vVideo) < 0) return false;
            if (outType.SetGUID(ref kSub, ref vH264) < 0) return false;
            if (outType.SetUINT32(ref kBitrate, bitrate) < 0) return false;
            if (outType.SetUINT32(ref kInterlace, 2) < 0) return false; // Progressive
            if (outType.SetUINT64(ref kSize, Pack2((uint)_width, (uint)_height)) < 0) return false;
            if (outType.SetUINT64(ref kRate, Pack2((uint)fps, 1)) < 0) return false;
            if (outType.SetUINT64(ref kPar, Pack2(1, 1)) < 0) return false;

            if (writer.AddStream(outType, out uint streamIndex) < 0) return false;

            if (MFCreateMediaType(out inType) < 0 || inType == null) return false;
            Guid vRgb32 = MFVideoFormat_RGB32, kStride = MF_MT_DEFAULT_STRIDE;
            if (inType.SetGUID(ref kMajor, ref vVideo) < 0) return false;
            if (inType.SetGUID(ref kSub, ref vRgb32) < 0) return false;
            if (inType.SetUINT32(ref kInterlace, 2) < 0) return false;
            if (inType.SetUINT64(ref kSize, Pack2((uint)_width, (uint)_height)) < 0) return false;
            if (inType.SetUINT64(ref kRate, Pack2((uint)fps, 1)) < 0) return false;
            if (inType.SetUINT64(ref kPar, Pack2(1, 1)) < 0) return false;
            if (inType.SetUINT32(ref kStride, (uint)(_width * 4)) < 0) return false;

            if (writer.SetInputMediaType(streamIndex, inType, null) < 0) return false;
            if (writer.BeginWriting() < 0) return false;

            _writer = writer;
            _videoStreamIndex = streamIndex;
            writer = null; // ownership transferred
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (writer != null) try { Marshal.ReleaseComObject(writer); } catch { }
            if (inType != null) try { Marshal.ReleaseComObject(inType); } catch { }
            if (outType != null) try { Marshal.ReleaseComObject(outType); } catch { }
            if (attrs != null) try { Marshal.ReleaseComObject(attrs); } catch { }
        }
    }

    /// <summary>
    /// 写入一帧画面，使用真实时钟时间戳与持续时长（100 纳秒为单位），确保最终视频总时长与录制时长完全一致。
    /// </summary>
    public void WriteFrame(Bitmap frame, long sampleTimeHns, long durationHns)
    {
        lock (_lock)
        {
            if (_disposed || _finalized || _writer == null) return;

            int copyW = Math.Min(_width, frame.Width);
            int copyH = Math.Min(_height, frame.Height);
            if (copyW <= 0 || copyH <= 0) return;

            uint bufferBytes = (uint)(_width * _height * 4);
            IMFMediaBuffer? buffer = null;
            IMFSample? sample = null;
            BitmapData? bd = null;

            try
            {
                bd = frame.LockBits(new Rectangle(0, 0, copyW, copyH), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                CheckHr(MFCreateMemoryBuffer(bufferBytes, out buffer), "MFCreateMemoryBuffer");
                CheckHr(buffer.Lock(out IntPtr pDst, out _, out _), "Buffer.Lock");
                try
                {
                    unsafe
                    {
                        byte* srcBase = (byte*)bd.Scan0;
                        byte* dstBase = (byte*)pDst;
                        int dstRowBytes = _width * 4;
                        int copyRowBytes = copyW * 4;
                        for (int y = 0; y < copyH; y++)
                        {
                            Buffer.MemoryCopy(srcBase + y * bd.Stride, dstBase + y * dstRowBytes, dstRowBytes, copyRowBytes);
                        }
                    }
                }
                finally
                {
                    buffer.Unlock();
                }

                CheckHr(buffer.SetCurrentLength(bufferBytes), "SetCurrentLength");
                CheckHr(MFCreateSample(out sample), "MFCreateSample");
                CheckHr(sample.AddBuffer(buffer), "AddBuffer");
                CheckHr(sample.SetSampleTime(Math.Max(0, sampleTimeHns)), "SetSampleTime");
                CheckHr(sample.SetSampleDuration(Math.Max(10_000, durationHns)), "SetSampleDuration");
                CheckHr(_writer.WriteSample(_videoStreamIndex, sample), "WriteSample");
                FrameCount++;
            }
            finally
            {
                if (bd != null) try { frame.UnlockBits(bd); } catch { }
                if (sample != null) try { Marshal.ReleaseComObject(sample); } catch { }
                if (buffer != null) try { Marshal.ReleaseComObject(buffer); } catch { }
            }
        }
    }

    public void Complete()
    {
        lock (_lock)
        {
            if (_disposed || _finalized || _writer == null) return;
            _finalized = true;
            try
            {
                _writer.Finalize();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (!_finalized && _writer != null)
            {
                try { _writer.Finalize(); } catch { }
                _finalized = true;
            }
            _disposed = true;

            if (_writer != null)
            {
                try { Marshal.ReleaseComObject(_writer); } catch { }
                _writer = null;
            }
            if (_mfStarted)
            {
                try { MFShutdown(); } catch { }
                _mfStarted = false;
            }
        }
    }

    private static ulong Pack2(uint hi, uint lo) => ((ulong)hi << 32) | lo;

    private static void CheckHr(int hr, string step)
    {
        if (hr < 0) throw new COMException($"Media Foundation {step} failed (0x{hr:X8})", hr);
    }
}
