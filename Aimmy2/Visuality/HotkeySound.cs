using System.IO;
using System.Runtime.InteropServices;

namespace Visuality
{
    internal enum HotkeyTone { On, Off, Neutral }

    /// <summary>
    /// Short tones for the hotkeys, made in memory (no sound files): rising for on, falling for off, two equal blips for
    /// anything else (the next model). They play through Windows' default output at the system volume.
    /// PlaySound reads the tone while it plays, after the call returns, so each tone lives in native memory that is never
    /// moved or freed (about 13 KB each), not in a managed array the garbage collector could move.
    /// </summary>
    internal static class HotkeySound
    {
        private const uint SND_ASYNC = 0x0001, SND_NODEFAULT = 0x0002, SND_MEMORY = 0x0004;

        [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
        private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);

        private const int SampleRate = 44100;
        private const double Amplitude = 0.2;        // of full scale
        private const int NoteMs = 70, GapMs = 25, FadeMs = 6;

        private static readonly Lazy<IntPtr> On = new(() => Make(587.33, 880.0));     // D5 -> A5
        private static readonly Lazy<IntPtr> Off = new(() => Make(880.0, 587.33));    // A5 -> D5
        private static readonly Lazy<IntPtr> Neutral = new(() => Make(739.99, 739.99)); // F#5 twice

        /// <summary>Plays the tone without waiting for it (a new tone cuts the one playing).</summary>
        public static void Play(HotkeyTone tone)
        {
            try
            {
                IntPtr wave = tone switch { HotkeyTone.On => On.Value, HotkeyTone.Off => Off.Value, _ => Neutral.Value };
                if (wave != IntPtr.Zero) PlaySound(wave, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
            }
            catch (Exception ex)
            {
                Other.LogManager.Log(Other.LogManager.LogLevel.Warning, $"The hotkey sound couldn't play: {ex.Message}");
            }
        }

        /// <summary>The WAV in native memory that stays for the life of the process (PlaySound may still be reading it at exit).</summary>
        private static IntPtr Make(params double[] notes)
        {
            try
            {
                byte[] wave = Wave(notes);
                IntPtr native = Marshal.AllocHGlobal(wave.Length);
                Marshal.Copy(wave, 0, native, wave.Length);
                return native;
            }
            catch (Exception ex)
            {
                Other.LogManager.Log(Other.LogManager.LogLevel.Warning, $"The hotkey sound couldn't be made: {ex.Message}");
                return IntPtr.Zero;
            }
        }

        /// <summary>16-bit mono PCM WAV: each note a sine with a short fade in and out (no clicks), a gap between notes.</summary>
        internal static byte[] Wave(IReadOnlyList<double> notes)
        {
            int noteSamples = SampleRate * NoteMs / 1000, gapSamples = SampleRate * GapMs / 1000, fadeSamples = SampleRate * FadeMs / 1000;
            int totalSamples = notes.Count * noteSamples + Math.Max(0, notes.Count - 1) * gapSamples;
            int dataBytes = totalSamples * 2;

            using var stream = new MemoryStream(44 + dataBytes);
            using (var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
            {
                w.Write("RIFF"u8);
                w.Write(36 + dataBytes);
                w.Write("WAVE"u8);
                w.Write("fmt "u8);
                w.Write(16);                 // PCM header size
                w.Write((short)1);           // PCM
                w.Write((short)1);           // mono
                w.Write(SampleRate);
                w.Write(SampleRate * 2);     // bytes per second
                w.Write((short)2);           // block align
                w.Write((short)16);          // bits per sample
                w.Write("data"u8);
                w.Write(dataBytes);

                for (int n = 0; n < notes.Count; n++)
                {
                    if (n > 0)
                        for (int i = 0; i < gapSamples; i++) w.Write((short)0);
                    for (int i = 0; i < noteSamples; i++)
                    {
                        double envelope = Math.Min(1.0, Math.Min(i, noteSamples - 1 - i) / (double)fadeSamples);
                        double sample = Math.Sin(2 * Math.PI * notes[n] * i / SampleRate) * Amplitude * envelope;
                        w.Write((short)Math.Round(sample * short.MaxValue));
                    }
                }
            }
            return stream.ToArray();
        }
    }
}
