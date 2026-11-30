using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BroadcastControlUI.Services;

/// <summary>
/// Zero-dependency low-latency Windows headphone/speaker audio monitor (48kHz 16-bit Stereo PCM)
/// streaming directly from BroadcastEngineService over TCP audio.subscribe.
/// </summary>
public sealed class AudioMonitorPlayer : IDisposable
{
    private const int WaveMapper = -1;
    private const ushort WaveFormatPcm = 1;
    private const uint WhdrDone = 0x00000001;
    private const int BufferCount = 8;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr hWaveOut, int uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hWaveOut);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hWaveOut);

    private CancellationTokenSource? _cts;
    private Task? _worker;
    private volatile float _volume = 0.85f;
    private volatile bool _active;

    public bool IsActive => _active;
    public string Source { get; private set; } = "off";

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0.0f, 1.0f);
    }

    public void Start(string host, int port, string source)
    {
        Stop();
        Source = source;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _active = true;
        _worker = Task.Run(() => StreamLoop(host, port, source, token), token);
    }

    public void Stop()
    {
        _active = false;
        Source = "off";
        try { _cts?.Cancel(); } catch { }
        try { _worker?.Wait(500); } catch { }
        _cts?.Dispose();
        _cts = null;
        _worker = null;
    }

    private void StreamLoop(string host, int port, string source, CancellationToken ct)
    {
        IntPtr hWaveOut = IntPtr.Zero;
        IntPtr[] hdrPtrs = new IntPtr[BufferCount];
        IntPtr[] dataPtrs = new IntPtr[BufferCount];
        int[] dataCaps = new int[BufferCount];
        bool[] prepared = new bool[BufferCount];
        int hdrSize = Marshal.SizeOf<WAVEHDR>();

        try
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WaveFormatPcm,
                nChannels = 2,
                nSamplesPerSec = 48000,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = 48000 * 4,
                cbSize = 0
            };

            if (waveOutOpen(out hWaveOut, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0 || hWaveOut == IntPtr.Zero)
            {
                return;
            }

            for (int i = 0; i < BufferCount; i++)
            {
                hdrPtrs[i] = Marshal.AllocHGlobal(hdrSize);
                dataCaps[i] = 16384; // > 7680 bytes (40ms stereo 48kHz s16)
                dataPtrs[i] = Marshal.AllocHGlobal(dataCaps[i]);
                var hdr = new WAVEHDR { lpData = dataPtrs[i], dwBufferLength = 0, dwFlags = WhdrDone };
                Marshal.StructureToPtr(hdr, hdrPtrs[i], false);
            }

            using var tcp = new TcpClient { NoDelay = true };
            tcp.Connect(host, port);
            using var stream = tcp.GetStream();
            stream.ReadTimeout = 2000;

            // Subscribe to continuous PCM stream on same ControlServer port (9550)
            byte[] subPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = 1,
                method = "audio.subscribe",
                @params = new { source }
            });
            byte[] subHdr = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(subHdr, (uint)subPayload.Length);
            stream.Write(subHdr, 0, 4);
            stream.Write(subPayload, 0, subPayload.Length);
            stream.Flush();

            // Read JSON ack frame
            byte[] ackHdr = new byte[4];
            if (!ReadExact(stream, ackHdr, 4, ct)) return;
            uint ackLen = BinaryPrimitives.ReadUInt32BigEndian(ackHdr);
            if (ackLen == 0 || ackLen > 65536) return;
            byte[] ackBuf = new byte[ackLen];
            if (!ReadExact(stream, ackBuf, (int)ackLen, ct)) return;

            byte[] lenHdr = new byte[4];
            byte[] pcmBuf = new byte[16384];
            int slot = 0;

            while (!ct.IsCancellationRequested)
            {
                if (!ReadExact(stream, lenHdr, 4, ct)) break;
                uint byteLen = BinaryPrimitives.ReadUInt32BigEndian(lenHdr);
                if (byteLen == 0 || byteLen > 65536) break;
                if (pcmBuf.Length < byteLen) pcmBuf = new byte[byteLen];
                if (!ReadExact(stream, pcmBuf, (int)byteLen, ct)) break;

                // Apply live volume gain cleanly on 16-bit PCM samples
                float vol = _volume;
                if (vol < 0.995f)
                {
                    int sampleCount = (int)byteLen / 2;
                    for (int i = 0; i < sampleCount; i++)
                    {
                        short s = BinaryPrimitives.ReadInt16LittleEndian(pcmBuf.AsSpan(i * 2, 2));
                        int scaled = (int)(s * vol);
                        if (scaled > short.MaxValue) scaled = short.MaxValue;
                        else if (scaled < short.MinValue) scaled = short.MinValue;
                        BinaryPrimitives.WriteInt16LittleEndian(pcmBuf.AsSpan(i * 2, 2), (short)scaled);
                    }
                }

                // Wait briefly if target slot is still playing
                int waitLoops = 0;
                while (!ct.IsCancellationRequested && prepared[slot] && waitLoops < 50)
                {
                    var cur = Marshal.PtrToStructure<WAVEHDR>(hdrPtrs[slot]);
                    if ((cur.dwFlags & WhdrDone) != 0) break;
                    Thread.Sleep(5);
                    waitLoops++;
                }

                if (prepared[slot])
                {
                    waveOutUnprepareHeader(hWaveOut, hdrPtrs[slot], hdrSize);
                    prepared[slot] = false;
                }

                if (dataCaps[slot] < byteLen)
                {
                    Marshal.FreeHGlobal(dataPtrs[slot]);
                    dataCaps[slot] = (int)byteLen;
                    dataPtrs[slot] = Marshal.AllocHGlobal(dataCaps[slot]);
                }

                Marshal.Copy(pcmBuf, 0, dataPtrs[slot], (int)byteLen);
                var nextHdr = new WAVEHDR
                {
                    lpData = dataPtrs[slot],
                    dwBufferLength = byteLen,
                    dwFlags = 0
                };
                Marshal.StructureToPtr(nextHdr, hdrPtrs[slot], false);

                if (waveOutPrepareHeader(hWaveOut, hdrPtrs[slot], hdrSize) == 0)
                {
                    prepared[slot] = true;
                    waveOutWrite(hWaveOut, hdrPtrs[slot], hdrSize);
                }

                slot = (slot + 1) % BufferCount;
            }
        }
        catch
        {
            // Clean exit on cancel/disconnect
        }
        finally
        {
            if (hWaveOut != IntPtr.Zero)
            {
                waveOutReset(hWaveOut);
                for (int i = 0; i < BufferCount; i++)
                {
                    if (prepared[i] && hdrPtrs[i] != IntPtr.Zero)
                    {
                        waveOutUnprepareHeader(hWaveOut, hdrPtrs[i], hdrSize);
                    }
                }
                waveOutClose(hWaveOut);
            }
            for (int i = 0; i < BufferCount; i++)
            {
                if (dataPtrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(dataPtrs[i]);
                if (hdrPtrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(hdrPtrs[i]);
            }
            _active = false;
        }
    }

    private static bool ReadExact(NetworkStream stream, byte[] buf, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count && !ct.IsCancellationRequested)
        {
            try
            {
                int n = stream.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            catch (IOException)
            {
                if (ct.IsCancellationRequested) return false;
                return false;
            }
        }
        return got == count;
    }

    public void Dispose() => Stop();
}
