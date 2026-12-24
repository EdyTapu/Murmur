using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Murmur;

public sealed record InputDevice(string Id, string Name);

/// Records the microphone as 16 kHz mono floats, the format the speech model takes.
///
/// The device is opened when a dictation starts and closed when it ends, so
/// Windows shows the microphone in use only while Murmur is listening, and a
/// device that was plugged in or changed since last time is simply picked up.
public sealed class AudioRecorder
{
    /// RMS above which a buffer counts as voice, for the hands-free silence stop.
    private const float VoiceRms = 0.015f;

    private readonly object gate = new();
    private readonly List<float> samples = [];
    private WasapiCapture? capture;
    private float loudestRms, peakLevel;
    private long lastVoiceAt;

    /// 0...1 microphone level while recording. Raised on the capture thread.
    public event Action<float>? Level;

    public static List<InputDevice> InputDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(device => new InputDevice(device.ID, device.FriendlyName)).ToList();
    }

    /// Open the chosen microphone, or the Windows default when it is "" or unplugged.
    /// Throws when there is no microphone or Windows will not open it.
    public void Start(string deviceId)
    {
        Stop();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .FirstOrDefault(candidate => candidate.ID == deviceId)
            ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);

        // Windows converts the device's own format to this one for us.
        var opened = new WasapiCapture(device) { WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Transcriber.SampleRate, 1) };
        opened.DataAvailable += (sender, data) => Append(sender, data.Buffer, data.BytesRecorded);
        opened.RecordingStopped += (_, stopped) =>
        {
            if (stopped.Exception != null) Log.Info("Recording stopped: " + stopped.Exception.Message);
        };
        lock (gate)
        {
            samples.Clear();
            loudestRms = peakLevel = 0;
            lastVoiceAt = 0;
            capture = opened;
        }
        try
        {
            opened.StartRecording();
        }
        catch
        {
            Stop();
            throw;
        }
        Log.Info($"Recording from {device.FriendlyName}, opened in {clock.ElapsedMilliseconds} ms");
    }

    private void Append(object? sender, byte[] buffer, int bytes)
    {
        var chunk = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, bytes));
        if (chunk.Length == 0) return;
        double sum = 0;
        foreach (var sample in chunk) sum += sample * sample;
        var rms = (float)Math.Sqrt(sum / chunk.Length);
        float level;
        lock (gate)
        {
            // A capture that was already replaced can still deliver a last buffer.
            if (!ReferenceEquals(sender, capture)) return;
            samples.AddRange(chunk);
            if (rms > VoiceRms) lastVoiceAt = Environment.TickCount64;
            loudestRms = Math.Max(loudestRms, rms);
            peakLevel = Math.Max(peakLevel * 0.7f, rms);
            level = Math.Min(1, peakLevel * 18);
        }
        Level?.Invoke(level);
    }

    /// Stop and return everything recorded.
    public float[] Stop()
    {
        WasapiCapture? closing;
        float[] recorded;
        lock (gate)
        {
            closing = capture;
            capture = null;
            recorded = samples.ToArray();
            samples.Clear();
        }
        // Closing waits for the capture thread; keep that off the caller's thread.
        if (closing != null) Task.Run(closing.Dispose);
        return recorded;
    }

    /// The most recent audio, for the live preview.
    public float[] Snapshot(double maxSeconds)
    {
        lock (gate)
        {
            var count = Math.Min(samples.Count, (int)(maxSeconds * Transcriber.SampleRate));
            return samples.GetRange(samples.Count - count, count).ToArray();
        }
    }

    public double CapturedSeconds { get { lock (gate) return (double)samples.Count / Transcriber.SampleRate; } }

    /// False while the microphone delivers nothing but digital silence.
    public bool HasSignal { get { lock (gate) return loudestRms > 0.0001f; } }

    public bool HasDetectedVoice { get { lock (gate) return lastVoiceAt != 0; } }

    public double SecondsSinceLastVoice
    {
        get { lock (gate) return lastVoiceAt == 0 ? double.PositiveInfinity : (Environment.TickCount64 - lastVoiceAt) / 1000.0; }
    }
}

/// Mutes the speakers while dictating, and only ever undoes its own mute.
public sealed class OutputMuter
{
    private MMDevice? muted;

    public void Mute()
    {
        if (muted != null) return;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device.AudioEndpointVolume.Mute) return;  // the user's own mute stays theirs
            device.AudioEndpointVolume.Mute = true;
            muted = device;
        }
        catch (COMException)
        {
            // No output device: nothing to mute.
        }
    }

    public void Restore()
    {
        if (muted == null) return;
        try { muted.AudioEndpointVolume.Mute = false; }
        catch (COMException error) { Log.Info("Could not unmute: " + error.Message); }
        muted.Dispose();
        muted = null;
    }
}
