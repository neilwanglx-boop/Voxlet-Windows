using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace VoiceInput.Core;

/// <summary>Delivers 16 kHz mono float samples in small chunks.</summary>
public interface IAudioSource : IDisposable
{
    /// <summary>Raised on a background thread.</summary>
    event Action<float[]>? Data;

    void Start();

    /// <summary>Stops capture; all audio captured so far has been delivered when this returns.</summary>
    void Stop();
}

public static class AudioFormat
{
    public const int SampleRate = 16_000;

    /// <summary>Loudness of a chunk mapped to 0…1 for the waveform (−55 dBFS → 0, −15 dBFS → 1).</summary>
    public static float Level(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        var rms = Math.Sqrt(sum / samples.Length);
        var db = 20 * Math.Log10(rms + 1e-9);
        return (float)Math.Clamp((db + 55) / 40, 0, 1);
    }

    public static float Rms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        return (float)Math.Sqrt(sum / samples.Length);
    }
}

/// <summary>Microphone capture through the classic waveIn API (default device, resampled by Windows to 16 kHz mono).</summary>
public sealed class MicrophoneSource : IAudioSource
{
    private const int BufferMilliseconds = 40;
    private const int BufferCount = 10;
    private const int BytesPerBuffer = AudioFormat.SampleRate * 2 * BufferMilliseconds / 1000;
    private static readonly int HeaderSize = Marshal.SizeOf<Native.WAVEHDR>();

    private IntPtr device;
    private readonly IntPtr[] headers = new IntPtr[BufferCount];
    private AutoResetEvent? signal;
    private Thread? thread;
    private volatile bool running;
    private int next;
    private readonly object deliverLock = new();

    public event Action<float[]>? Data;

    public static bool HasDevice => Native.waveInGetNumDevs() > 0;

    public void Start()
    {
        if (!HasDevice) throw new InvalidOperationException("No microphone found");
        var format = new Native.WAVEFORMATEX
        {
            wFormatTag = 1,
            nChannels = 1,
            nSamplesPerSec = AudioFormat.SampleRate,
            nAvgBytesPerSec = AudioFormat.SampleRate * 2,
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0,
        };
        signal = new AutoResetEvent(false);
        var result = Native.waveInOpen(out device, Native.WAVE_MAPPER, ref format,
            signal.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, Native.CALLBACK_EVENT);
        if (result != Native.MMSYSERR_NOERROR)
        {
            signal.Dispose();
            signal = null;
            throw new InvalidOperationException($"Couldn't open the microphone (error {result})");
        }

        for (var i = 0; i < BufferCount; i++)
        {
            var header = Marshal.AllocHGlobal(HeaderSize);
            var data = Marshal.AllocHGlobal(BytesPerBuffer);
            Marshal.StructureToPtr(new Native.WAVEHDR { lpData = data, dwBufferLength = BytesPerBuffer }, header, false);
            Native.waveInPrepareHeader(device, header, HeaderSize);
            Native.waveInAddBuffer(device, header, HeaderSize);
            headers[i] = header;
        }
        next = 0;
        running = true;
        thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Microphone" };
        thread.Start();
        Native.waveInStart(device);
    }

    private void Loop()
    {
        while (running)
        {
            signal!.WaitOne(100);
            DeliverCompleted(requeue: true);
        }
    }

    /// <summary>Buffers complete in the order they were queued, so walk them round-robin from <see cref="next"/>.</summary>
    private void DeliverCompleted(bool requeue)
    {
        lock (deliverLock)
        {
            for (var walked = 0; walked < BufferCount; walked++)
            {
                var header = headers[next];
                var hdr = Marshal.PtrToStructure<Native.WAVEHDR>(header);
                if ((hdr.dwFlags & Native.WHDR_DONE) == 0) break;
                var count = (int)hdr.dwBytesRecorded / 2;
                if (count > 0)
                {
                    var pcm = new short[count];
                    Marshal.Copy(hdr.lpData, pcm, 0, count);
                    var samples = new float[count];
                    for (var i = 0; i < count; i++) samples[i] = pcm[i] / 32768f;
                    Data?.Invoke(samples);
                }
                if (requeue && running)
                {
                    hdr.dwFlags &= ~Native.WHDR_DONE;
                    hdr.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(hdr, header, false);
                    Native.waveInAddBuffer(device, header, HeaderSize);
                }
                else
                {
                    // Mark as consumed so a second pass doesn't deliver it again.
                    hdr.dwBytesRecorded = 0;
                    hdr.dwFlags &= ~Native.WHDR_DONE;
                    Marshal.StructureToPtr(hdr, header, false);
                }
                next = (next + 1) % BufferCount;
            }
        }
    }

    public void Stop()
    {
        if (device == IntPtr.Zero) return;
        running = false;
        thread?.Join(1000);
        // Returns every queued buffer (the current one partially filled) marked as done.
        Native.waveInReset(device);
        DeliverCompleted(requeue: false);
        foreach (var header in headers)
        {
            if (header == IntPtr.Zero) continue;
            Native.waveInUnprepareHeader(device, header, HeaderSize);
        }
        Native.waveInClose(device);
        device = IntPtr.Zero;
        for (var i = 0; i < BufferCount; i++)
        {
            if (headers[i] == IntPtr.Zero) continue;
            var hdr = Marshal.PtrToStructure<Native.WAVEHDR>(headers[i]);
            Marshal.FreeHGlobal(hdr.lpData);
            Marshal.FreeHGlobal(headers[i]);
            headers[i] = IntPtr.Zero;
        }
        signal?.Dispose();
        signal = null;
    }

    public void Dispose() => Stop();
}

/// <summary>Plays a WAV file as if it were the microphone, in real time; used to test the whole flow without speaking.</summary>
public sealed class FileAudioSource : IAudioSource
{
    private readonly float[] samples;
    private readonly double speed;
    private Thread? thread;
    private volatile bool running;
    private readonly ManualResetEventSlim stopped = new(true);

    public event Action<float[]>? Data;

    /// <summary>True once the whole file has been played (silence follows until Stop).</summary>
    public bool Finished { get; private set; }

    public FileAudioSource(string path, double speed = 1)
    {
        samples = WaveFile.Read(path);
        this.speed = speed;
    }

    public double DurationSeconds => samples.Length / (double)AudioFormat.SampleRate;

    public void Start()
    {
        running = true;
        stopped.Reset();
        thread = new Thread(Loop) { IsBackground = true, Name = "FileAudio" };
        thread.Start();
    }

    private void Loop()
    {
        const int chunk = AudioFormat.SampleRate / 25; // 40 ms
        var position = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long sent = 0;
        while (running)
        {
            float[] block;
            if (position < samples.Length)
            {
                var n = Math.Min(chunk, samples.Length - position);
                block = samples.AsSpan(position, n).ToArray();
                position += n;
                if (position >= samples.Length) Finished = true;
            }
            else
            {
                block = new float[chunk];
            }
            Data?.Invoke(block);
            sent += block.Length;
            var due = sent / (double)AudioFormat.SampleRate / speed * 1000;
            var wait = (int)(due - clock.ElapsedMilliseconds);
            if (wait > 0) Thread.Sleep(wait);
        }
        stopped.Set();
    }

    public void Stop()
    {
        running = false;
        stopped.Wait(1000);
    }

    public void Dispose() => Stop();
}

/// <summary>Minimal RIFF/WAVE reader (PCM 16-bit or float 32-bit), downmixed and resampled to 16 kHz mono.</summary>
public static class WaveFile
{
    public static float[] Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("Not a WAV file");
        reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("Not a WAV file");
        int channels = 1, rate = AudioFormat.SampleRate, bits = 16, format = 1;
        byte[]? data = null;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadInt32();
            if (id == "fmt ")
            {
                format = reader.ReadInt16();
                channels = reader.ReadInt16();
                rate = reader.ReadInt32();
                reader.ReadInt32();
                reader.ReadInt16();
                bits = reader.ReadInt16();
                if (size > 16) reader.ReadBytes(size - 16);
            }
            else if (id == "data")
            {
                data = reader.ReadBytes(size);
            }
            else
            {
                reader.ReadBytes(size + (size & 1));
            }
        }
        if (data == null) throw new InvalidDataException("The WAV file has no audio data");

        float[] interleaved;
        if (bits == 16)
        {
            interleaved = new float[data.Length / 2];
            for (var i = 0; i < interleaved.Length; i++) interleaved[i] = BitConverter.ToInt16(data, i * 2) / 32768f;
        }
        else if (bits == 32 && format == 3)
        {
            interleaved = new float[data.Length / 4];
            Buffer.BlockCopy(data, 0, interleaved, 0, interleaved.Length * 4);
        }
        else
        {
            throw new InvalidDataException($"Unsupported WAV format ({bits}-bit)");
        }

        var frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++) sum += interleaved[i * channels + c];
            mono[i] = sum / channels;
        }
        return rate == AudioFormat.SampleRate ? mono : Resample(mono, rate, AudioFormat.SampleRate);
    }

    private static float[] Resample(float[] input, int from, int to)
    {
        var output = new float[(long)input.Length * to / from];
        var ratio = (double)from / to;
        for (var i = 0; i < output.Length; i++)
        {
            var position = i * ratio;
            var index = (int)position;
            var frac = (float)(position - index);
            var a = input[Math.Min(index, input.Length - 1)];
            var b = input[Math.Min(index + 1, input.Length - 1)];
            output[i] = a + (b - a) * frac;
        }
        return output;
    }

    public static void Write(string path, ReadOnlySpan<float> samples)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(AudioFormat.SampleRate);
        writer.Write(AudioFormat.SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length * 2);
        foreach (var s in samples) writer.Write((short)Math.Clamp(s * 32767f, -32768f, 32767f));
    }
}
