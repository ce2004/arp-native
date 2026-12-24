using System;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;

namespace Arp
{
    /// <summary>
    /// A small FLAC decoder for the tests. It is written from the format
    /// description and shares no code with the encoder except the checksums, and
    /// it throws on anything that does not add up, the MD5 included.
    /// </summary>
    internal sealed class FlacDecoder
    {
        public int Rate, Channels, Bits;
        public long Samples;
        public int[][] Audio;

        private readonly byte[] _b;
        private long _pos; // in bits

        private FlacDecoder(byte[] b) => _b = b;

        public static FlacDecoder Decode(byte[] file)
        {
            var d = new FlacDecoder(file);
            d.Run();
            return d;
        }

        private uint U(int bits)
        {
            uint v = 0;
            for (int i = 0; i < bits; i++, _pos++)
                v = (v << 1) | (uint)((_b[_pos >> 3] >> (int)(7 - (_pos & 7))) & 1);
            return v;
        }

        private int S(int bits) => (int)(U(bits) << (32 - bits)) >> (32 - bits);

        private static void Need(bool ok, string what)
        {
            if (!ok) throw new InvalidDataException("FLAC: " + what);
        }

        private void Run()
        {
            Need(U(32) == 0x664C6143, "signature");
            Need(U(8) == 0x80 && U(24) == 34, "metadata header");
            Need(U(16) == 4096 && U(16) == 4096, "block size");
            uint minFrame = U(24), maxFrame = U(24);
            Rate = (int)U(20);
            Channels = (int)U(3) + 1;
            Bits = (int)U(5) + 1;
            Samples = ((long)U(4) << 32) | U(32);
            var digest = _b.AsSpan((int)(_pos / 8), 16).ToArray();
            _pos += 128;

            Audio = new int[Channels][];
            for (int c = 0; c < Channels; c++) Audio[c] = new int[Samples];

            long done = 0;
            for (long frame = 0; _pos / 8 < _b.Length; frame++)
            {
                int start = (int)(_pos / 8);
                Need(U(16) == 0xFFF8, "sync");
                uint sizeCode = U(4);
                U(4);
                uint assignment = U(4), depth = U(3);
                Need(depth == (Bits == 16 ? 4u : 6u) && U(1) == 0, "frame depth");

                uint lead = U(8);
                int ones = BitOperations.LeadingZeroCount(~(lead << 24));
                long number = ones == 0 ? lead : lead & (0x7Fu >> ones);
                for (int i = 1; i < ones; i++) { Need(U(2) == 2, "frame number"); number = (number << 6) | U(6); }
                Need(number == frame, "frame order");

                int n = sizeCode == 12 ? 4096 : (int)U(16) + 1;
                Need(FlacCrc.Crc8(_b.AsSpan(start, (int)(_pos / 8) - start)) == U(8), "header checksum");
                Need(assignment == 0 ? Channels == 1 : Channels == 2, "channel assignment");

                var x = new int[Channels][];
                for (int c = 0; c < Channels; c++)
                    x[c] = Subframe(n, Bits + ((assignment is 8 or 10) && c == 1 || assignment == 9 && c == 0 ? 1 : 0));
                _pos = (_pos + 7) / 8 * 8 + 16;
                int length = (int)(_pos / 8) - start;
                Need(FlacCrc.Crc16(_b.AsSpan(start, length)) == 0, "frame checksum");
                Need(maxFrame == 0 || (length >= minFrame && length <= maxFrame), "frame size range");

                for (int i = 0; i < n; i++)
                {
                    int a = x[0][i], b = Channels == 2 ? x[1][i] : 0;
                    if (assignment == 8) b = a - b;
                    else if (assignment == 9) a += b;
                    else if (assignment == 10)
                    {
                        int mid = (a << 1) | (b & 1);
                        a = (mid + b) >> 1;
                        b = (mid - b) >> 1;
                    }
                    Audio[0][done + i] = a;
                    if (Channels == 2) Audio[1][done + i] = b;
                }
                done += n;
            }
            Need(done == Samples, "sample total");

            if (Array.TrueForAll(digest, v => v == 0)) return;
            int width = Bits / 8, p = 0;
            var pcm = new byte[Samples * Channels * width];
            for (long i = 0; i < Samples; i++)
                for (int c = 0; c < Channels; c++)
                    for (int k = 0; k < width; k++) pcm[p++] = (byte)(Audio[c][i] >> (8 * k));
            Need(MD5.HashData(pcm).AsSpan().SequenceEqual(digest), "MD5");
        }

        private int[] Subframe(int n, int bits)
        {
            var x = new int[n];
            Need(U(1) == 0, "subframe padding");
            int type = (int)U(6);
            Need(U(1) == 0, "wasted bits");
            if (type == 0) { Array.Fill(x, S(bits)); return x; }
            if (type == 1) { for (int i = 0; i < n; i++) x[i] = S(bits); return x; }

            bool lpc = type >= 32;
            int order = lpc ? type - 31 : type - 8;
            Need(order >= 0 && order <= (lpc ? 12 : 4), "predictor order");
            for (int i = 0; i < order; i++) x[i] = S(bits);

            int shift = 0;
            int[] c;
            if (lpc)
            {
                int precision = (int)U(4) + 1;
                shift = S(5);
                Need(precision < 16 && shift >= 0, "coefficients");
                c = new int[order];
                for (int i = 0; i < order; i++) c[i] = S(precision);
            }
            else
            {
                c = new[] { Array.Empty<int>(), new[] { 1 }, new[] { 2, -1 }, new[] { 3, -3, 1 }, new[] { 4, -6, 4, -1 } }[order];
            }

            uint method = U(2);
            Need(method < 2, "residual method");
            int partitions = 1 << (int)U(4);
            Need(n % partitions == 0 && n / partitions >= order, "partitions");
            for (int p = 0, i = order; p < partitions; p++)
            {
                int k = (int)U(method == 1 ? 5 : 4);
                Need(k != (method == 1 ? 31 : 15), "escape code");
                for (; i < (p + 1) * (n / partitions); i++)
                {
                    uint q = 0;
                    while (U(1) == 0) q++;
                    uint u = (q << k) | U(k);
                    long sum = 0;
                    for (int j = 0; j < order; j++) sum += (long)c[j] * x[i - 1 - j];
                    x[i] = (int)((sum >> shift) + ((int)(u >> 1) ^ -(int)(u & 1)));
                }
            }
            return x;
        }
    }

    /// <summary>FLAC checks, run as part of the self test.</summary>
    internal static class FlacTest
    {
        public static void Run(string dir, Action<bool, string> check)
        {
            foreach (int bits in new[] { 16, 24 })
                foreach (int channels in new[] { 1, 2 })
                    foreach (string kind in new[] { "music", "noise", "silence", "rails", "short", "empty" })
                        RoundTrip(dir, check, kind, bits, channels);

            var tone = Signal("music", 48000 * 4, 2);
            string wav = Write(dir, "size.wav", RecordingFile.Wav, 48000, 2, 24, tone);
            string flac = Write(dir, "size.flac", RecordingFile.Flac, 48000, 2, 24, tone);
            check(new FileInfo(flac).Length < new FileInfo(wav).Length * 0.8, "FLAC is smaller than WAV");
            check(RecordingFile.Verify(flac, 2, 48000), "FLAC file verifies");
            check(!RecordingFile.Verify(flac, 1, 48000), "FLAC verify rejects a channel mismatch");
            check(!RecordingFile.Verify(flac, 2, 44100), "FLAC verify rejects a rate mismatch");

            // Past frame 128 the frame number takes more than one byte, and
            // 384000 is a rate only the file header can state.
            string high = Write(dir, "high.flac", RecordingFile.Flac, 384000, 2, 24, Signal("music", 4096 * 140, 2));
            check(FlacDecoder.Decode(File.ReadAllBytes(high)).Rate == 384000, "384000 Hz decodes");

            check(RecordingFile.EffectiveBitDepth(RecordingFile.Flac, 32) == 24, "FLAC is held to 24 bits");
            check(RecordingFile.EffectiveBitDepth(RecordingFile.Wav, 32) == 32, "WAV keeps 32 bits");

            var cfg = new Config(Path.Combine(dir, "format.json"));
            check(cfg.FileFormat == RecordingFile.Wav, "file format defaults to WAV");
            cfg.FileFormat = RecordingFile.Flac;
            cfg.Save();
            check(new Config(cfg.FilePath).FileFormat == RecordingFile.Flac, "file format survives a save");

            Crash(dir, check, tone);
        }

        private static void RoundTrip(string dir, Action<bool, string> check, string kind, int bits, int channels)
        {
            string name = kind + bits + "x" + channels;
            float[] audio = Signal(kind, kind == "empty" ? 0 : kind == "short" ? 9 : 20000, channels);
            string error = null;
            try
            {
                var d = FlacDecoder.Decode(File.ReadAllBytes(
                    Write(dir, name + ".flac", RecordingFile.Flac, 48000, channels, bits, audio)));
                byte[] wav = File.ReadAllBytes(Write(dir, name + ".wav", RecordingFile.Wav, 48000, channels, bits, audio));
                if (d.Samples != audio.Length / channels) error = "length " + d.Samples;
                int p = 80;
                for (int i = 0; i < d.Samples && error == null; i++)
                    for (int c = 0; c < channels; c++)
                        for (int k = 0; k < bits / 8; k++)
                            if (wav[p++] != (byte)(d.Audio[c][i] >> (8 * k))) error = "differs from WAV at sample " + i;
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            check(error == null, "FLAC " + name + " matches the WAV exactly" + (error == null ? "" : ": " + error));
        }

        private static void Crash(string dir, Action<bool, string> check, float[] audio)
        {
            // The state of the file on disk between two flushes.
            string path = Path.Combine(dir, "crash.flac");
            byte[] flushed, later;
            using (var w = new FlacWriter(path, 48000, 2, 24))
            {
                w.Write(audio, 0, audio.Length / 2);
                w.Flush();
                flushed = ReadShared(path);
                w.Write(audio, audio.Length / 2, audio.Length / 2);
                w.Flush();
                later = ReadShared(path);
            }
            check(FlacDecoder.Decode(flushed).Samples == audio.Length / 4 / 4096 * 4096, "a flushed FLAC file already decodes");

            // Header from the first flush, audio cut in the middle of a frame.
            flushed.AsSpan(0, FlacWriter.AudioStart).CopyTo(later);
            long full = audio.Length / 2 / 4096 * 4096;
            Damage(later, "whole frames", full);
            Damage(later.AsSpan(0, later.Length - 1000).ToArray(), "a cut frame", full - 4096);
            var zeros = new byte[later.Length + 3_000_000];
            later.CopyTo(zeros, 0);
            Damage(zeros, "trailing zeros", full - 4096);

            void Damage(byte[] file, string what, long expected)
            {
                string p = Path.Combine(dir, "damaged.flac");
                File.WriteAllBytes(p, file);
                long samples = -1;
                try { if (RecordingFile.Repair(p)) samples = FlacDecoder.Decode(File.ReadAllBytes(p)).Samples; }
                catch (Exception) { }
                check(samples == expected, "FLAC repair with " + what + " (expected " + expected + ", got " + samples + ")");
            }

            string junk = Path.Combine(dir, "junk.flac");
            File.WriteAllBytes(junk, new byte[200]);
            check(!RecordingFile.Repair(junk), "repair refuses a file that is not FLAC");
            check(new FileInfo(junk).Length == 200, "a refused file is left alone");
        }

        private static byte[] ReadShared(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var b = new byte[fs.Length];
            fs.ReadExactly(b);
            return b;
        }

        internal static string Write(string dir, string name, string format, int rate, int channels, int bits, float[] audio)
        {
            string path = Path.Combine(dir, name);
            using var w = RecordingFile.Create(path, format, rate, channels, bits);
            // Uneven pieces, so blocks never line up with the writes.
            for (int at = 0; at < audio.Length; at += 1022)
                w.Write(audio, at, Math.Min(1022, audio.Length - at));
            return path;
        }

        internal static float[] Signal(string kind, int frames, int channels)
        {
            var rng = new Random(7);
            var x = new float[frames * channels];
            for (int i = 0; i < frames; i++)
            {
                double t = i / 48000.0;
                double tone = 0.3 * Math.Sin(2 * Math.PI * 220 * t) + 0.15 * Math.Sin(2 * Math.PI * 1370 * t) *
                              Math.Exp(-(t * 3 % 1) * 4);
                for (int c = 0; c < channels; c++)
                {
                    double v = kind switch
                    {
                        "noise" => rng.NextDouble() * 2 - 1,
                        "silence" => 0,
                        // Full scale opposite channels drive the side signal to its limit.
                        "rails" => (rng.Next(2) == 0 ? 1 : -1) * (c == 0 ? 1.5 : -1.5),
                        _ => tone * (c == 0 ? 1 : 0.8) + (rng.NextDouble() - 0.5) * 0.002,
                    };
                    x[i * channels + c] = (float)v;
                }
            }
            return x;
        }
    }
}
