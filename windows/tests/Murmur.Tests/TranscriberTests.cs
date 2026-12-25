using System.Diagnostics;
using System.IO;
using Xunit.Abstractions;

namespace Murmur.Tests;

/// Runs the real speech model. Needs the model that the app downloads on first
/// launch; point MURMUR_DATA at the app's data folder, or the tests pass as no-ops.
public class TranscriberTests(ITestOutputHelper output)
{
    private static readonly string TestWav = Path.Combine(
        AppPaths.Models, "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming", "test_wavs", "0.wav");

    [Fact]
    public async Task TranscribesSpeechAndSkipsSilence()
    {
        if (!File.Exists(TestWav)) return;
        using var transcriber = new Transcriber();
        await transcriber.LoadAsync();
        Assert.Equal(ModelPhase.Ready, transcriber.State.Phase);

        var samples = WavFile.Read(TestWav);
        var clock = Stopwatch.StartNew();
        var text = transcriber.Transcribe(samples);
        output.WriteLine($"{samples.Length / 16000.0:F1} s of audio in {clock.ElapsedMilliseconds} ms: {text}");
        Assert.True(text.Split(' ').Length > 5, text);

        // A minute of the same speech, the length of a long hands-free dictation.
        var minute = Enumerable.Repeat(samples, (int)Math.Ceiling(60.0 * 16000 / samples.Length)).SelectMany(s => s).ToArray();
        clock.Restart();
        var longText = transcriber.Transcribe(minute);
        output.WriteLine($"{minute.Length / 16000.0:F1} s of audio in {clock.ElapsedMilliseconds} ms, {longText.Split(' ').Length} words");
        Assert.True(longText.Length > text.Length * 3);

        // Silence and a key click are not speech: Parakeet alone answers "Yeah." to these.
        var click = new float[16000];
        for (var i = 4000; i < 4080; i++) click[i] = 0.5f;
        Assert.Equal("", transcriber.Transcribe(new float[32000]));
        Assert.Equal("", transcriber.Transcribe(click));
    }
}
