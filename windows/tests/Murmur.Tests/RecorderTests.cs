using System.Diagnostics;
using NAudio.CoreAudioApi;
using Xunit.Abstractions;

namespace Murmur.Tests;

/// Opens the real microphones. Passes as a no-op on a machine without one.
public class RecorderTests(ITestOutputHelper output)
{
    [Fact]
    public void EveryMicrophoneDeliversSixteenKilohertzMono()
    {
        foreach (var device in AudioRecorder.InputDevices())
        {
            var recorder = new AudioRecorder();
            var clock = Stopwatch.StartNew();
            recorder.Start(device.Id);
            var opened = clock.ElapsedMilliseconds;
            Thread.Sleep(1000);
            var seconds = recorder.CapturedSeconds;
            var samples = recorder.Stop();
            output.WriteLine($"{device.Name}: opened in {opened} ms, {seconds:F2} s captured in the next second");

            // Whatever the device's own format, a second of recording is about a second of 16 kHz audio.
            Assert.InRange(seconds, 0.7, 1.1);
            Assert.Equal(seconds, samples.Length / 16000.0, 3);
            Assert.All(samples, sample => Assert.InRange(sample, -1.5f, 1.5f));
        }
    }

    [Fact]
    public void MuterOnlyUndoesItsOwnMute()
    {
        using var enumerator = new MMDeviceEnumerator();
        if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) return;
        var volume = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioEndpointVolume;
        var before = volume.Mute;
        output.WriteLine("speakers muted before the test: " + before);

        var muter = new OutputMuter();
        muter.Mute();
        Assert.True(volume.Mute);
        muter.Restore();
        // Speakers the user had already muted stay muted.
        Assert.Equal(before, volume.Mute);
    }
}
