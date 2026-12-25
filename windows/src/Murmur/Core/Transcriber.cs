using System.Diagnostics;
using System.IO;
using System.Net.Http;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SherpaOnnx;

namespace Murmur;

public enum ModelPhase { NotLoaded, Downloading, Loading, Ready, Failed }

/// <param name="Progress">0...1 while downloading.</param>
public readonly record struct ModelState(ModelPhase Phase, double Progress = 0, string? Error = null);

/// Speech-to-text, all on this PC: NVIDIA Parakeet Unified 0.6B (int8), the same
/// model the Mac app runs, through sherpa-onnx on the CPU.
public sealed class Transcriber : IDisposable
{
    public const int SampleRate = 16_000;

    private const string ModelName = "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming";
    private const string Downloads = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/";

    // Parakeet turns a short speech-free clip (a key click, a breath) into "Yeah."
    // or "Okay.", so a clip is only transcribed once Silero VAD hears speech in it.
    private const float SpeechThreshold = 0.5f;
    private const int VadWindow = 512;

    private readonly object gate = new();
    private OfflineRecognizer? recognizer;
    private VoiceActivityDetector? vad;

    public ModelState State { get; private set; } = new(ModelPhase.NotLoaded);

    /// Raised on a background thread.
    public event Action<ModelState>? StateChanged;

    private void Set(ModelState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    /// Download the models if they are missing (about 500 MB, once), then load and warm them.
    public async Task LoadAsync()
    {
        if (State.Phase is not (ModelPhase.NotLoaded or ModelPhase.Failed)) return;
        try
        {
            var model = Path.Combine(AppPaths.Models, ModelName);
            if (!File.Exists(Path.Combine(model, "tokens.txt")))
            {
                var archive = Path.Combine(AppPaths.Models, "unified.tar.bz2");
                await DownloadAsync(Downloads + ModelName + ".tar.bz2", archive,
                    fraction => Set(new(ModelPhase.Downloading, fraction)));
                Set(new(ModelPhase.Loading));
                await ExtractAsync(archive, AppPaths.Models);
                File.Delete(archive);
            }
            var vadModel = Path.Combine(AppPaths.Models, "silero_vad.onnx");
            await DownloadAsync(Downloads + "silero_vad.onnx", vadModel, _ => { });

            Set(new(ModelPhase.Loading));
            await Task.Run(() =>
            {
                var config = new OfflineRecognizerConfig();
                config.ModelConfig.Transducer.Encoder = Path.Combine(model, "encoder.int8.onnx");
                config.ModelConfig.Transducer.Decoder = Path.Combine(model, "decoder.int8.onnx");
                config.ModelConfig.Transducer.Joiner = Path.Combine(model, "joiner.int8.onnx");
                config.ModelConfig.Tokens = Path.Combine(model, "tokens.txt");
                config.ModelConfig.ModelType = "nemo_transducer";
                config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
                var loaded = new OfflineRecognizer(config);

                var vadConfig = new VadModelConfig();
                vadConfig.SileroVad.Model = vadModel;
                vadConfig.SileroVad.Threshold = SpeechThreshold;
                vadConfig.SileroVad.MinSpeechDuration = 0.1f;
                vadConfig.SileroVad.WindowSize = VadWindow;
                vadConfig.SampleRate = SampleRate;
                lock (gate)
                {
                    recognizer = loaded;
                    vad = new VoiceActivityDetector(vadConfig, 30);
                }
                // The first decode is slow; spend it here, not on the first dictation.
                Decode(new float[SampleRate]);
            });
            Set(new(ModelPhase.Ready));
            Log.Info("Parakeet Unified ready");
        }
        catch (Exception error)
        {
            // Anything from a dropped connection to a damaged model file ends up
            // as one message on the Home page, with Retry.
            Log.Info("Speech model failed to load: " + error);
            Set(new(ModelPhase.Failed, Error: error.Message));
        }
    }

    /// Transcribe 16 kHz mono samples. Returns "" when the clip holds no speech.
    public string Transcribe(float[] samples)
    {
        lock (gate)
        {
            if (recognizer == null) throw new InvalidOperationException("The speech model is not loaded.");
            return HasSpeech(samples) ? Decode(samples) : "";
        }
    }

    private string Decode(float[] samples)
    {
        lock (gate)
        {
            using var stream = recognizer!.CreateStream();
            stream.AcceptWaveform(SampleRate, samples);
            recognizer.Decode(stream);
            return stream.Result.Text.Trim();
        }
    }

    private bool HasSpeech(float[] samples)
    {
        vad!.Reset();
        vad.Clear();
        var window = new float[VadWindow];
        for (var start = 0; start + VadWindow <= samples.Length; start += VadWindow)
        {
            Array.Copy(samples, start, window, 0, VadWindow);
            vad.AcceptWaveform(window);
            if (vad.IsSpeechDetected() || !vad.IsEmpty()) return true;
        }
        return false;
    }

    private static async Task DownloadAsync(string url, string destination, Action<double> progress)
    {
        if (File.Exists(destination)) return;
        Log.Info("Downloading " + url);
        var partial = destination + ".part";
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        await using (var source = await response.Content.ReadAsStreamAsync())
        await using (var file = File.Create(partial))
        {
            var buffer = new byte[1 << 20];
            long done = 0;
            for (int read; (read = await source.ReadAsync(buffer)) > 0;)
            {
                await file.WriteAsync(buffer.AsMemory(0, read));
                done += read;
                if (total > 0) progress((double)done / total);
            }
        }
        File.Move(partial, destination, true);
    }

    /// Windows ships bsdtar, which reads .tar.bz2; .NET has no bzip2 of its own.
    private static async Task ExtractAsync(string archive, string directory)
    {
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        using var process = Process.Start(new ProcessStartInfo(tar)
        {
            ArgumentList = { "-xf", archive, "-C", directory },
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
        }) ?? throw new IOException("Could not start tar.exe");
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Could not unpack the speech model: " + errors.Trim());
    }

    public void Dispose()
    {
        lock (gate)
        {
            recognizer?.Dispose();
            vad?.Dispose();
            recognizer = null;
        }
    }
}

public static class WavFile
{
    /// Read any PCM or float WAV as 16 kHz mono samples.
    public static float[] Read(string path)
    {
        using var reader = new WaveFileReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels == 2) source = new StereoToMonoSampleProvider(source);
        if (source.WaveFormat.SampleRate != Transcriber.SampleRate)
            source = new WdlResamplingSampleProvider(source, Transcriber.SampleRate);
        var samples = new List<float>();
        var buffer = new float[Transcriber.SampleRate];
        for (int read; (read = source.Read(buffer, 0, buffer.Length)) > 0;)
            samples.AddRange(buffer.AsSpan(0, read).ToArray());
        return samples.ToArray();
    }
}
