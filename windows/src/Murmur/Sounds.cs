using System.IO;
using System.Media;

namespace Murmur;

/// The two quiet blips that mark the start and end of a dictation.
public static class Sounds
{
    private static readonly SoundPlayer StartSound = Blip(1320, 0.09);
    private static readonly SoundPlayer DoneSound = Blip(660, 0.11);

    public static void PlayStart() => StartSound.Play();

    public static void PlayDone() => DoneSound.Play();

    /// A short sine that dies away, as a WAV held in memory.
    private static SoundPlayer Blip(double hertz, double seconds)
    {
        const int rate = 44_100;
        var count = (int)(rate * seconds);
        var wav = new MemoryStream();
        using (var writer = new BinaryWriter(wav, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + count * 2);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);      // PCM
            writer.Write((short)1);      // mono
            writer.Write(rate);
            writer.Write(rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(count * 2);
            for (var i = 0; i < count; i++)
            {
                var time = (double)i / rate;
                var envelope = Math.Min(1, time / 0.004) * Math.Exp(-time / (seconds / 4));
                writer.Write((short)(Math.Sin(2 * Math.PI * hertz * time) * envelope * 0.2 * short.MaxValue));
            }
        }
        wav.Position = 0;
        var player = new SoundPlayer(wav);
        player.Load();
        return player;
    }
}
