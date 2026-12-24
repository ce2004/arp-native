using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;

namespace Arp
{
    /// <summary>What the recorder needs from a file it is writing.</summary>
    internal interface IRecordingWriter : IDisposable
    {
        string Path { get; }
        bool IsClosed { get; }
        /// <summary>Audio bytes produced so far, for the storage readout.</summary>
        long DataBytes { get; }
        void Write(float[] samples, int offset, int count);
        void Flush(bool toDisk = false);
        void Close();
    }

    /// <summary>Picks the writer, checker and repairer that suit a recording's format.</summary>
    internal static class RecordingFile
    {
        public const string Wav = "wav";
        public const string Flac = "flac";

        /// <summary>
        /// FLAC stops at 24 bits here. Few players can open 32-bit FLAC, and
        /// Windows delivers 32-bit float, which carries 24 bits of precision.
        /// </summary>
        public static int EffectiveBitDepth(string format, int bitDepth) =>
            format == Flac && bitDepth > 24 ? 24 : bitDepth;

        public static IRecordingWriter Create(string path, string format, int sampleRate, int channels, int bitDepth) =>
            format == Flac
                ? new FlacWriter(path, sampleRate, channels, bitDepth)
                : new Rf64Writer(path, sampleRate, channels, bitDepth);

        private static bool IsFlac(string path) =>
            path.EndsWith("." + Flac, StringComparison.OrdinalIgnoreCase);

        public static bool Verify(string path, int channels = 0, int rate = 0) =>
            IsFlac(path) ? FlacFile.Verify(path, channels, rate) : WavFile.Verify(path, channels, rate);

        public static bool Repair(string path) =>
            IsFlac(path) ? FlacFile.Repair(path) : WavFile.Repair(path);
    }

    /// <summary>
    /// Streams a FLAC file at the highest standard compression effort: 4096
    /// sample blocks, prediction up to order 12 fitted through several windows,
    /// every stereo arrangement tried, and an exact search for the residual
    /// coding. Samples are quantised exactly as Rf64Writer does it, so the same
    /// audio decodes to the same numbers in either format.
    /// </summary>
    internal sealed class FlacWriter : IRecordingWriter
    {
        internal const int BlockSize = 4096;
        internal const int AudioStart = 42; // "fLaC", block header, STREAMINFO

        private FileStream _fs;
        private readonly int _channels, _sampleRate, _bits;
        private readonly int[][] _signals;   // left, right, mid, side
        private readonly FlacSubframe[] _sub;
        private readonly FlacEncoder _encoder = new();
        private readonly FlacBits _out = new();
        private readonly byte[] _pcm;
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private byte[] _digest = new byte[16]; // zero means not known yet
        private int _filled;
        private long _frameNumber;
        private long _samplesWritten;
        private bool _writeFailed;
        private int _minFrame = int.MaxValue, _maxFrame;

        public string Path { get; }
        public long DataBytes { get; private set; }
        public bool IsClosed => _fs == null;

        public FlacWriter(string path, int sampleRate, int channels, int bitDepth)
        {
            if (bitDepth != 16 && bitDepth != 24)
                throw new ArgumentException("Unsupported FLAC bit depth: " + bitDepth);
            if (channels != 1 && channels != 2)
                throw new ArgumentException("Unsupported FLAC channel count: " + channels);
            if (sampleRate < 1 || sampleRate > 655350)
                throw new ArgumentException("Unsupported FLAC sample rate: " + sampleRate);

            Path = path;
            _sampleRate = sampleRate;
            _channels = channels;
            _bits = bitDepth;
            int signals = channels == 2 ? 4 : 1;
            _signals = new int[signals][];
            _sub = new FlacSubframe[signals];
            for (int i = 0; i < signals; i++)
            {
                _signals[i] = new int[BlockSize];
                _sub[i] = new FlacSubframe();
            }
            _pcm = new byte[BlockSize * channels * (bitDepth / 8)];

            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            _fs.Write(StreamInfo());
        }

        private byte[] StreamInfo()
        {
            var h = new byte[AudioStart];
            h[0] = (byte)'f'; h[1] = (byte)'L'; h[2] = (byte)'a'; h[3] = (byte)'C';
            h[4] = 0x80; // last metadata block, type STREAMINFO
            h[7] = 34;
            BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(8), BlockSize);
            BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(10), BlockSize);
            int min = _maxFrame == 0 ? 0 : _minFrame;
            h[12] = (byte)(min >> 16); h[13] = (byte)(min >> 8); h[14] = (byte)min;
            h[15] = (byte)(_maxFrame >> 16); h[16] = (byte)(_maxFrame >> 8); h[17] = (byte)_maxFrame;
            // The total is a 36-bit field where zero means unknown.
            ulong total = _samplesWritten < 1L << 36 ? (ulong)_samplesWritten : 0;
            ulong packed = ((ulong)_sampleRate << 44) | ((ulong)(_channels - 1) << 41) |
                           ((ulong)(_bits - 1) << 36) | total;
            BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(18), packed);
            _digest.CopyTo(h, 26);
            return h;
        }

        /// <summary>Writes interleaved normalised floats, clipped to [-1, 1].</summary>
        public void Write(float[] samples, int offset, int count)
        {
            if (_fs == null) throw new ObjectDisposedException(nameof(FlacWriter));

            float scale = _bits == 16 ? 32767f : 8388607f;
            int end = offset + count - count % _channels;
            for (int i = offset; i < end; i += _channels)
            {
                for (int c = 0; c < _channels; c++)
                {
                    float v = samples[i + c];
                    v = v > 1f ? 1f : v < -1f ? -1f : v;
                    _signals[c][_filled] = (int)MathF.Round(v * scale);
                }
                if (++_filled == BlockSize) EncodeBlock();
            }
        }

        private void EncodeBlock()
        {
            int n = _filled;
            if (n == 0) return;
            _filled = 0;

            HashBlock(n);

            int assignment = 0, first = 0, second = 0;
            _encoder.Analyse(_signals[0], n, _bits, _sub[0]);
            if (_channels == 2)
            {
                int[] l = _signals[0], r = _signals[1], m = _signals[2], s = _signals[3];
                for (int i = 0; i < n; i++)
                {
                    m[i] = (l[i] + r[i]) >> 1;
                    s[i] = l[i] - r[i];
                }
                _encoder.Analyse(r, n, _bits, _sub[1]);
                _encoder.Analyse(m, n, _bits, _sub[2]);
                _encoder.Analyse(s, n, _bits + 1, _sub[3]);

                long bl = _sub[0].Size, br = _sub[1].Size, bm = _sub[2].Size, bs = _sub[3].Size;
                long best = bl + br;
                assignment = 1; first = 0; second = 1;
                if (bl + bs < best) { best = bl + bs; assignment = 8; first = 0; second = 3; }
                if (bs + br < best) { best = bs + br; assignment = 9; first = 3; second = 1; }
                if (bm + bs < best) { assignment = 10; first = 2; second = 3; }
            }

            _out.Clear();
            WriteFrameHeader(n, assignment);
            _sub[first].WriteTo(_out, _signals[first], n);
            if (_channels == 2) _sub[second].WriteTo(_out, _signals[second], n);
            _out.Align();
            _out.Write(FlacCrc.Crc16(_out.Span), 16);
            _out.Align();

            _writeFailed = true; // until the write returns
            _fs.Write(_out.Span);
            _writeFailed = false;
            int size = _out.Span.Length;
            _minFrame = Math.Min(_minFrame, size);
            _maxFrame = Math.Max(_maxFrame, size);
            DataBytes += size;
            _samplesWritten += n;
            _frameNumber++;
        }

        private void HashBlock(int n)
        {
            int p = 0;
            for (int i = 0; i < n; i++)
            {
                for (int c = 0; c < _channels; c++)
                {
                    int v = _signals[c][i];
                    _pcm[p++] = (byte)v;
                    _pcm[p++] = (byte)(v >> 8);
                    if (_bits == 24) _pcm[p++] = (byte)(v >> 16);
                }
            }
            _md5.AppendData(_pcm, 0, p);
        }

        private void WriteFrameHeader(int n, int assignment)
        {
            _out.Write(0xFFF8, 16); // sync code, fixed block size
            _out.Write(n == BlockSize ? 12u : 7u, 4);
            _out.Write(_sampleRate switch
            {
                88200 => 1u, 176400 => 2u, 192000 => 3u, 8000 => 4u, 16000 => 5u, 22050 => 6u,
                24000 => 7u, 32000 => 8u, 44100 => 9u, 48000 => 10u, 96000 => 11u,
                _ => 0u, // taken from STREAMINFO
            }, 4);
            _out.Write((uint)assignment, 4);
            _out.Write(_bits == 16 ? 4u : 6u, 3);
            _out.Write(0, 1);

            // The frame number uses the UTF-8 scheme, extended to 31 bits.
            uint v = (uint)_frameNumber;
            if (v < 0x80) _out.Write(v, 8);
            else
            {
                int extra = v < 0x800 ? 1 : v < 0x10000 ? 2 : v < 0x200000 ? 3 : v < 0x4000000 ? 4 : 5;
                _out.Write(((0xFFu << (7 - extra)) & 0xFF) | (v >> (6 * extra)), 8);
                for (int i = extra - 1; i >= 0; i--) _out.Write(0x80 | ((v >> (6 * i)) & 0x3F), 8);
            }

            if (n != BlockSize) _out.Write((uint)(n - 1), 16);
            _out.Align();
            _out.Write(FlacCrc.Crc8(_out.Span), 8);
            _out.Align();
        }

        /// <summary>
        /// Pushes finished blocks to the OS and updates the length in the
        /// header, so a file left behind by a crash already plays. At most one
        /// unfinished block, under a tenth of a second at 48 kHz, stays in memory.
        /// </summary>
        public void Flush(bool toDisk = false)
        {
            if (_fs == null) return;
            _fs.Flush();
            _fs.Seek(0, SeekOrigin.Begin);
            _fs.Write(StreamInfo());
            _fs.Seek(0, SeekOrigin.End);
            _fs.Flush(toDisk);
        }

        public void Close()
        {
            if (_fs == null) return;
            try
            {
                EncodeBlock();
                // A block lost to a full disk is in the checksum but not in the
                // file. No checksum is better than a wrong one.
                if (!_writeFailed) _digest = _md5.GetHashAndReset();
                Flush(true);
            }
            finally
            {
                _fs.Dispose();
                _fs = null;
                _md5.Dispose();
            }
        }

        public void Dispose() => Close();
    }

    /// <summary>Most significant bit first output buffer.</summary>
    internal sealed class FlacBits
    {
        private byte[] _buf = new byte[1 << 16];
        private int _len;
        private ulong _acc;
        private int _accBits;

        public ReadOnlySpan<byte> Span => new(_buf, 0, _len);

        public void Clear() { _len = 0; _acc = 0; _accBits = 0; }

        /// <summary>Appends the low bits of a value, 32 at most.</summary>
        public void Write(uint value, int bits)
        {
            if (bits == 0) return;
            if (bits < 32) value &= (1u << bits) - 1;
            _acc = (_acc << bits) | value;
            _accBits += bits;
            if (_len + 8 > _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
            while (_accBits >= 8)
            {
                _accBits -= 8;
                _buf[_len++] = (byte)(_acc >> _accBits);
            }
        }

        public void WriteRice(uint u, int k)
        {
            uint q = u >> k;
            while (q >= 31) { Write(0, 31); q -= 31; }
            Write(1, (int)q + 1);
            Write(u, k);
        }

        /// <summary>Pads with zero bits to a whole byte.</summary>
        public void Align()
        {
            if (_accBits > 0) Write(0, 8 - _accBits);
        }
    }

    /// <summary>The coding chosen for one channel of one block.</summary>
    internal sealed class FlacSubframe
    {
        public enum Kind { Constant, Verbatim, Fixed, Lpc }

        public Kind Type;
        public long Size;       // in bits, header included
        public int Bits;
        public int Order;
        public int Precision, Shift;
        public readonly int[] Coefs = new int[FlacEncoder.MaxOrder];
        public uint[] Residual = new uint[FlacWriter.BlockSize]; // sign folded into bit 0
        public int PartitionOrder;
        public readonly int[] Rice = new int[1 << FlacEncoder.MaxPartitionOrder];

        public void WriteTo(FlacBits o, int[] x, int n)
        {
            uint type = Type switch
            {
                Kind.Constant => 0u,
                Kind.Verbatim => 1u,
                Kind.Fixed => 8u + (uint)Order,
                _ => 32u + (uint)(Order - 1),
            };
            o.Write(type << 1, 8);

            if (Type == Kind.Constant) { o.Write((uint)x[0], Bits); return; }
            if (Type == Kind.Verbatim)
            {
                for (int i = 0; i < n; i++) o.Write((uint)x[i], Bits);
                return;
            }

            for (int i = 0; i < Order; i++) o.Write((uint)x[i], Bits);
            if (Type == Kind.Lpc)
            {
                o.Write((uint)(Precision - 1), 4);
                o.Write((uint)Shift, 5);
                for (int i = 0; i < Order; i++) o.Write((uint)Coefs[i], Precision);
            }

            int paramBits = FlacEncoder.ParamBits(Bits);
            o.Write(paramBits == 5 ? 1u : 0u, 2);
            o.Write((uint)PartitionOrder, 4);
            int psize = n >> PartitionOrder;
            int pos = Order;
            for (int p = 0; p < 1 << PartitionOrder; p++)
            {
                int k = Rice[p];
                o.Write((uint)k, paramBits);
                for (int end = (p + 1) * psize; pos < end; pos++) o.WriteRice(Residual[pos], k);
            }
        }
    }

    /// <summary>Finds the smallest coding for one channel of one block.</summary>
    internal sealed class FlacEncoder
    {
        public const int MaxOrder = 12;
        public const int MaxPartitionOrder = 6;
        private const int OrdersPerWindow = 2;

        // Whole block, halves, then thirds: a partial window fits a predictor to
        // the steady part of a block when the rest of it holds a transient.
        private static readonly (double From, double To, double Taper)[] WindowShapes =
        {
            (0, 1, 0.5), (0, 1, 0.1), (0, 0.5, 0.2), (0.5, 1, 0.2),
            (0, 1 / 3.0, 0.2), (1 / 3.0, 2 / 3.0, 0.2), (2 / 3.0, 1, 0.2),
        };

        private readonly double[][] _windows = new double[WindowShapes.Length][];
        private int _windowLength;

        private readonly double[] _windowed = new double[FlacWriter.BlockSize];
        private readonly double[] _auto = new double[MaxOrder + 1];
        private readonly double[,] _lpc = new double[MaxOrder + 1, MaxOrder];
        private readonly double[] _error = new double[MaxOrder + 1];
        private readonly double[] _work = new double[MaxOrder];
        private readonly int[] _quantised = new int[MaxOrder];

        private uint[] _residual = new uint[FlacWriter.BlockSize];
        private readonly long[] _sums = new long[1 << MaxPartitionOrder];
        private readonly int[] _params = new int[1 << MaxPartitionOrder];
        private readonly int[] _bestParams = new int[1 << MaxPartitionOrder];
        private int _bestPartitionOrder;

        public static int ParamBits(int bits) => bits > 17 ? 5 : 4;

        public void Analyse(int[] x, int n, int bits, FlacSubframe best)
        {
            best.Bits = bits;

            bool constant = true;
            for (int i = 1; i < n && constant; i++) constant = x[i] == x[0];
            if (constant)
            {
                best.Type = FlacSubframe.Kind.Constant;
                best.Size = 8 + bits;
                return;
            }

            best.Type = FlacSubframe.Kind.Verbatim;
            best.Size = 8 + (long)bits * n;

            for (int order = 0; order <= 4 && order < n; order++)
            {
                if (!FixedResidual(x, n, order)) continue;
                long size = 8 + (long)order * bits + CodeResidual(n, order, bits);
                if (size < best.Size) Take(best, FlacSubframe.Kind.Fixed, order, size, 0, 0);
            }

            // Too short to fit a predictor that would pay for its own coefficients.
            if (n < 64) return;

            BuildWindows(n);
            int precision = bits > 17 ? 15 : 14;

            foreach (double[] window in _windows)
            {
                if (!SolveLpc(x, n, window)) continue;

                // The prediction error gives a close estimate of each order's
                // cost, so only the most promising orders are coded for real.
                int previous = 0;
                for (int attempt = 0; attempt < OrdersPerWindow; attempt++)
                {
                    int order = 0;
                    double lowest = double.MaxValue;
                    for (int o = 1; o <= MaxOrder; o++)
                    {
                        if (o == previous) continue;
                        double perSample = Math.Max(0, 0.5 * Math.Log2(Math.Max(_error[o], 1e-9) / n * 0.5));
                        double cost = perSample * (n - o) + o * (bits + precision);
                        if (cost < lowest) { lowest = cost; order = o; }
                    }
                    previous = order;

                    if (!Quantise(order, precision, out int shift)) continue;
                    if (!LpcResidual(x, n, order, shift)) continue;
                    long size = 8 + (long)order * (bits + precision) + 9 + CodeResidual(n, order, bits);
                    if (size < best.Size) Take(best, FlacSubframe.Kind.Lpc, order, size, precision, shift);
                }
            }
        }

        private void Take(FlacSubframe s, FlacSubframe.Kind type, int order, long size, int precision, int shift)
        {
            s.Type = type;
            s.Order = order;
            s.Size = size;
            s.Precision = precision;
            s.Shift = shift;
            Array.Copy(_quantised, s.Coefs, MaxOrder);
            s.PartitionOrder = _bestPartitionOrder;
            Array.Copy(_bestParams, s.Rice, 1 << _bestPartitionOrder);
            (s.Residual, _residual) = (_residual, s.Residual);
        }

        private void BuildWindows(int n)
        {
            if (_windowLength == n) return;
            _windowLength = n;
            for (int w = 0; w < WindowShapes.Length; w++)
            {
                var (from, to, taper) = WindowShapes[w];
                var win = new double[n];
                int start = (int)(from * n), length = (int)(to * n) - start;
                double edge = Math.Max(1, taper * length / 2);
                for (int i = 0; i < length; i++)
                {
                    double d = Math.Min(i + 0.5, length - i - 0.5);
                    win[start + i] = d >= edge ? 1 : 0.5 - 0.5 * Math.Cos(Math.PI * d / edge);
                }
                _windows[w] = win;
            }
        }

        /// <summary>Levinson-Durbin recursion, keeping the predictor of every order.</summary>
        private bool SolveLpc(int[] x, int n, double[] window)
        {
            for (int i = 0; i < n; i++) _windowed[i] = x[i] * window[i];
            for (int lag = 0; lag <= MaxOrder; lag++)
            {
                double sum = 0;
                int i = 0, end = n - lag;
                if (Vector.IsHardwareAccelerated)
                {
                    var acc = Vector<double>.Zero;
                    for (; i <= end - Vector<double>.Count; i += Vector<double>.Count)
                        acc += new Vector<double>(_windowed, i) * new Vector<double>(_windowed, i + lag);
                    sum = Vector.Sum(acc);
                }
                for (; i < end; i++) sum += _windowed[i] * _windowed[i + lag];
                _auto[lag] = sum;
            }
            if (_auto[0] <= 0) return false;

            double err = _auto[0];
            Array.Clear(_work);
            for (int i = 0; i < MaxOrder; i++)
            {
                double r = _auto[i + 1];
                for (int j = 0; j < i; j++) r -= _work[j] * _auto[i - j];
                r = err > 0 ? r / err : 0;

                _work[i] = r;
                for (int j = 0; j < i / 2; j++)
                {
                    double a = _work[j], b = _work[i - 1 - j];
                    _work[j] = a - r * b;
                    _work[i - 1 - j] = b - r * a;
                }
                if (i % 2 == 1) _work[i / 2] -= r * _work[i / 2];

                err = Math.Max(0, err * (1 - r * r));
                _error[i + 1] = err;
                for (int j = 0; j <= i; j++) _lpc[i + 1, j] = _work[j];
            }
            return true;
        }

        private bool Quantise(int order, int precision, out int shift)
        {
            shift = 0;
            double max = 0;
            for (int i = 0; i < order; i++) max = Math.Max(max, Math.Abs(_lpc[order, i]));
            if (!(max > 0) || double.IsInfinity(max)) return false;

            shift = Math.Clamp(precision - 2 - (int)Math.Floor(Math.Log2(max)), 0, 15);
            int high = (1 << (precision - 1)) - 1, low = -high - 1;
            double scale = 1 << shift, carry = 0;
            for (int i = 0; i < order; i++)
            {
                // Each rounding error is carried into the next coefficient.
                carry += _lpc[order, i] * scale;
                int q = (int)Math.Clamp(Math.Round(carry), low, high);
                _quantised[i] = q;
                carry -= q;
            }
            return true;
        }

        private unsafe bool LpcResidual(int[] x, int n, int order, int shift)
        {
            fixed (int* px = x, c = _quantised)
            fixed (uint* res = _residual)
            {
                for (int i = order; i < n; i++)
                {
                    long sum = 0;
                    int* h = px + i - 1;
                    for (int j = 0; j < order; j++) sum += (long)c[j] * h[-j];
                    long r = px[i] - (sum >> shift);
                    if (r > 0x3FFFFFFF || r < -0x3FFFFFFF) return false;
                    int v = (int)r;
                    res[i] = (uint)((v << 1) ^ (v >> 31));
                }
            }
            return true;
        }

        private bool FixedResidual(int[] x, int n, int order)
        {
            for (int i = order; i < n; i++)
            {
                long r = order switch
                {
                    0 => x[i],
                    1 => (long)x[i] - x[i - 1],
                    2 => x[i] - 2L * x[i - 1] + x[i - 2],
                    3 => x[i] - 3L * x[i - 1] + 3L * x[i - 2] - x[i - 3],
                    _ => x[i] - 4L * x[i - 1] + 6L * x[i - 2] - 4L * x[i - 3] + x[i - 4],
                };
                if (r > 0x3FFFFFFF || r < -0x3FFFFFFF) return false;
                int v = (int)r;
                _residual[i] = (uint)((v << 1) ^ (v >> 31));
            }
            return true;
        }

        /// <summary>
        /// Chooses the partitioning and Rice parameters for the current residual
        /// and returns the coded size in bits, exact for the parameters chosen.
        /// </summary>
        private long CodeResidual(int n, int order, int bits)
        {
            int paramBits = ParamBits(bits);
            int maxParam = paramBits == 5 ? 30 : 14;

            int top = 0;
            while (top < MaxPartitionOrder && n % (2 << top) == 0 && n >> (top + 1) > order) top++;

            int psize = n >> top;
            int pos = order;
            for (int p = 0; p < 1 << top; p++)
            {
                long sum = 0;
                for (int end = (p + 1) * psize; pos < end; pos++) sum += _residual[pos];
                _sums[p] = sum;
            }

            long bestSize = long.MaxValue;
            for (int po = top; po >= 0; po--)
            {
                int parts = 1 << po, size = n >> po;
                long total = 0;
                for (int p = 0; p < parts; p++)
                {
                    int count = p == 0 ? size - order : size;
                    long lowest = long.MaxValue;
                    int chosen = 0;
                    for (int k = 0; k <= maxParam; k++)
                    {
                        // Shifting drops half a step from each sample on average.
                        long quotients = k == 0 ? _sums[p] : Math.Max(0, _sums[p] - ((long)count << (k - 1)) + count / 2) >> k;
                        long cost = (long)(k + 1) * count + quotients;
                        if (cost < lowest) { lowest = cost; chosen = k; }
                        else if (cost > lowest) break;
                    }
                    _params[p] = chosen;
                    total += lowest + paramBits;
                }
                if (total < bestSize)
                {
                    bestSize = total;
                    _bestPartitionOrder = po;
                    Array.Copy(_params, _bestParams, parts);
                }
                for (int p = 0; p < parts / 2; p++) _sums[p] = _sums[2 * p] + _sums[2 * p + 1];
            }

            return 6 + Refine(n, order, paramBits, maxParam);
        }

        /// <summary>Settles each parameter by counting real bits either side of the estimate.</summary>
        private long Refine(int n, int order, int paramBits, int maxParam)
        {
            long total = 0;
            int size = n >> _bestPartitionOrder, pos = order;
            for (int p = 0; p < 1 << _bestPartitionOrder; p++)
            {
                int end = (p + 1) * size, count = end - pos, k = _bestParams[p];
                int below = Math.Max(0, k - 1), above = Math.Min(maxParam, k + 1);
                long a = 0, b = 0, c = 0;
                for (; pos < end; pos++)
                {
                    uint u = _residual[pos];
                    a += u >> below;
                    b += u >> k;
                    c += u >> above;
                }
                a += (long)(below + 1) * count;
                b += (long)(k + 1) * count;
                c += (long)(above + 1) * count;
                if (a < b && a <= c) { _bestParams[p] = below; b = a; }
                else if (c < b) { _bestParams[p] = above; b = c; }
                total += b + paramBits;
            }
            return total;
        }
    }

    internal static class FlacCrc
    {
        private static readonly byte[] Table8 = new byte[256];
        private static readonly ushort[] Table16 = new ushort[256];

        static FlacCrc()
        {
            for (int i = 0; i < 256; i++)
            {
                int a = i, b = i << 8;
                for (int j = 0; j < 8; j++)
                {
                    a = (a & 0x80) != 0 ? (a << 1) ^ 0x07 : a << 1;
                    b = (b & 0x8000) != 0 ? (b << 1) ^ 0x8005 : b << 1;
                }
                Table8[i] = (byte)a;
                Table16[i] = (ushort)b;
            }
        }

        public static byte Crc8(ReadOnlySpan<byte> data)
        {
            byte c = 0;
            foreach (byte b in data) c = Table8[c ^ b];
            return c;
        }

        /// <summary>Zero when run over a whole frame, its own checksum included.</summary>
        public static ushort Crc16(ReadOnlySpan<byte> data)
        {
            ushort c = 0;
            foreach (byte b in data) c = (ushort)((c << 8) ^ Table16[(c >> 8) ^ b]);
            return c;
        }
    }

    /// <summary>Checks and repairs FLAC files written by this program.</summary>
    internal static class FlacFile
    {
        public static bool Verify(string path, int expectedChannels = 0, int expectedRate = 0)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var head = new byte[FlacWriter.AudioStart + 16];
                int read = fs.ReadAtLeast(head, head.Length, false);
                if (!HasStreamInfo(head, read)) return false;

                ulong packed = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(18));
                int rate = (int)(packed >> 44), channels = (int)((packed >> 41) & 7) + 1;
                if ((packed & 0xFFFFFFFFF) == 0) return false;
                if (expectedChannels > 0 && channels != expectedChannels) return false;
                if (expectedRate > 0 && rate != expectedRate) return false;
                return ReadFrameHeader(head.AsSpan(0, read), FlacWriter.AudioStart, out long number, out _) && number == 0;
            }
            catch
            {
                return false;
            }
        }

        // Only this program's own layout, one metadata block and no more. Any
        // other FLAC file is refused rather than rewritten.
        private static bool HasStreamInfo(byte[] h, int length) =>
            length >= FlacWriter.AudioStart &&
            h[0] == 'f' && h[1] == 'L' && h[2] == 'a' && h[3] == 'C' &&
            h[4] == 0x80 && h[5] == 0 && h[6] == 0 && h[7] == 34;

        /// <summary>
        /// Cuts off a half written frame at the end and sets the length in the
        /// header from the last good one. Everything before it is untouched, so
        /// no copy of the whole recording is needed.
        /// </summary>
        public static bool Repair(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var head = new byte[FlacWriter.AudioStart];
                    if (!HasStreamInfo(head, fs.ReadAtLeast(head, head.Length, false))) return false;

                    if (!FindEnd(fs, out long end, out long samples))
                        throw new Exception("No complete audio frame found");

                    ulong packed = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(18));
                    ulong total = samples < 1L << 36 ? (ulong)samples : 0;
                    bool changed = end != fs.Length || (packed & 0xFFFFFFFFF) != total;
                    if (changed)
                    {
                        BinaryPrimitives.WriteUInt64BigEndian(head.AsSpan(18), packed & ~0xFFFFFFFFFUL | total);
                        // Frame sizes and the checksum describe the whole file
                        // and are no longer known. Zero is how FLAC says so.
                        Array.Clear(head, 12, 6);
                        Array.Clear(head, 26, 16);
                        fs.Seek(0, SeekOrigin.Begin);
                        fs.Write(head);
                        fs.SetLength(end);
                        fs.Flush(true);
                    }
                }
                return Verify(path);
            }
            catch (Exception e)
            {
                Log.Error("Error repairing FLAC: " + e.Message);
                return false;
            }
        }

        /// <summary>Works back from the end of the file to the last frame that can be trusted.</summary>
        private static bool FindEnd(FileStream fs, out long end, out long samples)
        {
            end = samples = 0;
            long audio = fs.Length - FlacWriter.AudioStart;
            for (long window = 1 << 20; ; window *= 4)
            {
                // A power cut can leave a long run of zeros, hence the widening.
                int size = (int)Math.Min(Math.Min(window, 1 << 28), audio);
                if (size <= 0) return false;
                long start = fs.Length - size;
                var buf = new byte[size];
                fs.Seek(start, SeekOrigin.Begin);
                fs.ReadExactly(buf);

                int next = -1;
                long nextNumber = 0;
                for (int i = size - 6; i >= 0; i--)
                {
                    if (buf[i] != 0xFF || buf[i + 1] != 0xF8) continue;
                    if (!ReadFrameHeader(buf, i, out long number, out int count)) continue;

                    // The last frame counts only if it is whole. Trailing zeros
                    // leave the checksum at zero too, so they do not qualify.
                    bool whole = FlacCrc.Crc16(buf.AsSpan(i)) == 0 && (buf[size - 1] | buf[size - 2]) != 0;
                    if (whole)
                    {
                        end = fs.Length;
                        samples = number * FlacWriter.BlockSize + count;
                        return true;
                    }
                    if (next >= 0 && nextNumber == number + 1 && FlacCrc.Crc16(buf.AsSpan(i, next - i)) == 0)
                    {
                        end = start + next;
                        samples = number * FlacWriter.BlockSize + count;
                        return true;
                    }
                    next = i;
                    nextNumber = number;
                }
                if (size == audio || window >= 1 << 28) return false;
            }
        }

        private static bool ReadFrameHeader(ReadOnlySpan<byte> b, int at, out long number, out int samples)
        {
            number = 0;
            samples = 0;
            if (at + 6 > b.Length || b[at] != 0xFF || b[at + 1] != 0xF8) return false;
            int sizeCode = b[at + 2] >> 4;
            if (sizeCode != 12 && sizeCode != 7) return false;

            int p = at + 4;
            int lead = b[p++];
            int extra = lead < 0x80 ? 0 : BitOperations.LeadingZeroCount((uint)(~lead & 0xFF)) - 24 - 1;
            if (lead >= 0x80 && (extra < 1 || extra > 5)) return false;
            if (p + extra + 3 > b.Length) return false;
            number = extra == 0 ? lead : lead & (0x3F >> extra);
            for (int i = 0; i < extra; i++)
            {
                if ((b[p] & 0xC0) != 0x80) return false;
                number = (number << 6) | (long)(b[p++] & 0x3F);
            }

            samples = FlacWriter.BlockSize;
            if (sizeCode == 7)
            {
                samples = ((b[p] << 8) | b[p + 1]) + 1;
                p += 2;
            }
            return FlacCrc.Crc8(b.Slice(at, p - at)) == b[p];
        }
    }
}
