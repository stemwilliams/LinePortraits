using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LinePortraits.Vision;

/// <summary>
/// Minimal H.264 .mp4 writer over the encoder built into Windows (Media Foundation's sink writer).
/// OpenCV can reach the same encoder but fixes the bit rate at about 25 Mbit/s for these frames, which
/// makes files too big to share. COM methods are called by their position in the interface.
/// </summary>
[SupportedOSPlatform("windows")]
sealed unsafe class Mp4Writer : IDisposable
{
    readonly int _width, _height;
    readonly long _frameTicks; // 100 ns units
    nint _writer;
    uint _stream;
    long _frame;
    bool _started;

    public Mp4Writer(string path, int width, int height, int fps, int bitsPerSecond)
    {
        if (width % 2 != 0 || height % 2 != 0) throw new ArgumentException("H.264 needs an even width and height.");
        (_width, _height, _frameTicks) = (width, height, 10_000_000L / fps);
        Check(MFStartup(0x00020070, 0), "start Media Foundation");
        _started = true;
        try
        {
            Check(MFCreateSinkWriterFromURL(path, 0, 0, out _writer), "create the movie file");
            nint output = VideoType(H264, fps), input = 0;
            try
            {
                SetUInt32(output, AvgBitrate, (uint)bitsPerSecond);
                SetUInt32(output, Mpeg2Profile, 100); // High
                uint stream;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Slot(_writer, 3))(_writer, output, &stream), "set up the H.264 encoder");
                _stream = stream;
                input = VideoType(Rgb32, fps);
                SetUInt32(input, DefaultStride, (uint)(width * 4)); // positive: rows run top to bottom
                Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Slot(_writer, 4))(_writer, _stream, input, 0), "set the frame format");
            }
            finally { Release(ref output); Release(ref input); }
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(_writer, 5))(_writer), "begin writing");
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Add one frame, BGRA, top row first.</summary>
    public void Write(byte[] bgra)
    {
        int size = _width * _height * 4;
        if (bgra.Length < size) throw new ArgumentException("Frame too small.");
        nint buffer = 0, sample = 0;
        try
        {
            Check(MFCreateMemoryBuffer((uint)size, out buffer), "allocate a frame");
            byte* data;
            Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, &data, null, null), "lock a frame");
            Marshal.Copy(bgra, 0, (nint)data, size);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(buffer, 4))(buffer), "unlock a frame");
            Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(buffer, 6))(buffer, (uint)size), "size a frame");
            Check(MFCreateSample(out sample), "create a frame");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(sample, 42))(sample, buffer), "fill a frame");
            Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(sample, 36))(sample, _frame * _frameTicks), "time a frame");
            Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(sample, 38))(sample, _frameTicks), "time a frame");
            Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)Slot(_writer, 6))(_writer, _stream, sample), "encode a frame");
            _frame++;
        }
        finally { Release(ref sample); Release(ref buffer); }
    }

    /// <summary>Write the index and close the file; without this it won't play.</summary>
    public void Finish() => Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(_writer, 11))(_writer), "finish the movie");

    public void Dispose()
    {
        Release(ref _writer);
        if (_started) { _started = false; MFShutdown(); }
    }

    nint VideoType(Guid format, int fps)
    {
        Check(MFCreateMediaType(out nint type), "describe the video");
        SetGuid(type, MajorType, Video);
        SetGuid(type, Subtype, format);
        SetUInt32(type, InterlaceMode, 2); // progressive
        SetUInt64(type, FrameSize, ((ulong)_width << 32) | (uint)_height);
        SetUInt64(type, FrameRate, ((ulong)fps << 32) | 1);
        SetUInt64(type, PixelAspect, (1UL << 32) | 1);
        return type;
    }

    static void SetUInt32(nint t, Guid key, uint v) => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Slot(t, 21))(t, &key, v), "describe the video");
    static void SetUInt64(nint t, Guid key, ulong v) => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Slot(t, 22))(t, &key, v), "describe the video");
    static void SetGuid(nint t, Guid key, Guid v) => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(t, 24))(t, &key, &v), "describe the video");

    static void* Slot(nint com, int index) => (*(void***)com)[index];

    static void Release(ref nint com)
    {
        if (com != 0) Marshal.Release(com);
        com = 0;
    }

    static void Check(int hr, string doing)
    {
        if (hr < 0) throw new InvalidOperationException($"Windows couldn't {doing} (0x{hr:X8}). {Marshal.GetExceptionForHR(hr)?.Message}");
    }

    static readonly Guid
        MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
        AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"),
        FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d"), FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"),
        PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), Mpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036"),
        DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6"),
        Video = new("73646976-0000-0010-8000-00aa00389b71"), H264 = new("34363248-0000-0010-8000-00aa00389b71"),
        Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");

    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out nint type);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out nint sample);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(uint size, out nint buffer);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] static extern int MFCreateSinkWriterFromURL(string url, nint stream, nint attributes, out nint writer);
}
