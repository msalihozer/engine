using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BroadcastControlUI.Services;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct PreviewShmHeaderNative
{
    public uint Magic;       // 0x42435056 ('BCPV')
    public uint Version;     // 1
    public uint Width;
    public uint Height;
    public uint ActiveSlot;  // 0 or 1
    public uint Flags;       // bit0=program, bit1=sdi_in
    public ulong FrameSeq;
    public fixed byte ProgramTc[16];
    public fixed byte SdiInTc[16];
    public fixed float ProgramVu[16];
    public fixed float SdiInVu[16];
    public fixed byte Reserved[64];
}

/// <summary>
/// Lock-free double-buffered Windows Shared Memory reader for zero-latency 25fps Program &amp; SDI In preview.
/// </summary>
public sealed class PreviewShmReader : IDisposable
{
    private const uint ExpectedMagic = 0x42435056u;

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private unsafe byte* _basePtr = null;
    private ulong _lastSeq;
    private string _shmName = "";

    public WriteableBitmap? ProgramBitmap { get; private set; }
    public WriteableBitmap? SdiInBitmap { get; private set; }
    public bool IsOpen => _mmf != null && _accessor != null;

    public bool TryOpen(string shmName)
    {
        if (IsOpen && _shmName == shmName) return true;
        Close();

        try
        {
            _mmf = MemoryMappedFile.OpenExisting(shmName, MemoryMappedFileRights.Read);
            _accessor = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            unsafe
            {
                byte* ptr = null;
                _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                _basePtr = ptr;
                var hdr = *(PreviewShmHeaderNative*)_basePtr;
                if (hdr.Magic != ExpectedMagic || hdr.Width == 0 || hdr.Height == 0 || hdr.Width > 1920 || hdr.Height > 1080)
                {
                    Close();
                    return false;
                }
                ProgramBitmap = new WriteableBitmap((int)hdr.Width, (int)hdr.Height, 96, 96, PixelFormats.Bgra32, null);
                SdiInBitmap = new WriteableBitmap((int)hdr.Width, (int)hdr.Height, 96, 96, PixelFormats.Bgra32, null);
            }
            _shmName = shmName;
            _lastSeq = 0;
            return true;
        }
        catch
        {
            Close();
            return false;
        }
    }

    public unsafe bool PollUpdate()
    {
        if (!IsOpen || _basePtr == null || ProgramBitmap == null || SdiInBitmap == null) return false;

        var hdr = *(PreviewShmHeaderNative*)_basePtr;
        if (hdr.Magic != ExpectedMagic || hdr.FrameSeq == _lastSeq) return false;

        uint slot = hdr.ActiveSlot & 1u;
        int w = (int)hdr.Width;
        int h = (int)hdr.Height;
        int stride = w * 4;
        long imageBytes = (long)stride * h;
        long slotOffset = sizeof(PreviewShmHeaderNative) + slot * (2 * imageBytes);

        if ((hdr.Flags & 1u) != 0)
        {
            ProgramBitmap.Lock();
            try
            {
                Buffer.MemoryCopy(_basePtr + slotOffset, (void*)ProgramBitmap.BackBuffer, imageBytes, imageBytes);
                ProgramBitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            finally
            {
                ProgramBitmap.Unlock();
            }
        }

        if ((hdr.Flags & 2u) != 0)
        {
            SdiInBitmap.Lock();
            try
            {
                Buffer.MemoryCopy(_basePtr + slotOffset + imageBytes, (void*)SdiInBitmap.BackBuffer, imageBytes, imageBytes);
                SdiInBitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            finally
            {
                SdiInBitmap.Unlock();
            }
        }

        _lastSeq = hdr.FrameSeq;
        return true;
    }

    public void Close()
    {
        unsafe
        {
            if (_accessor != null && _basePtr != null)
            {
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                _basePtr = null;
            }
        }
        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
        _shmName = "";
    }

    public void Dispose() => Close();
}
