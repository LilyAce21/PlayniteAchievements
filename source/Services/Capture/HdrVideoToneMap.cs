using System;
using System.Threading.Tasks;

namespace PlayniteAchievements.Services.Capture
{
    /// <summary>
    /// Converts a decoded 10-bit HDR10 video frame (P010: BT.2020 primaries, PQ transfer, limited range)
    /// into the 8-bit SDR NV12 (BT.709, limited range) the clip encoder and the overlay compositor work in.
    /// Without it the decoder's own 10-to-8-bit step leaves the PQ curve in place and the clip looks
    /// washed out in any SDR player.
    /// <para>
    /// Per pixel: Y'CbCr to R'G'B' (BT.2020), PQ to linear light, a luminance-preserving highlight
    /// shoulder so the HDR range rolls off instead of clipping, BT.2020 to BT.709 primaries, the
    /// BT.709 transfer curve, and back to Y'CbCr. Chroma is averaged over each 2x2 block, as 4:2:0
    /// needs. Pure arithmetic, so it unit-tests without Media Foundation.
    /// </para>
    /// </summary>
    internal static class HdrVideoToneMap
    {
        // Linear light of 1.0 in the output. Diffuse white in HDR games sits around 200 nits.
        private const double ReferenceWhiteNits = 203.0;
        // Below this fraction of the reference white the picture passes through unchanged; above it
        // highlights compress toward 1.0. The stretch factor makes the shoulder reach the HDR range.
        private const double ShoulderKnee = 0.75;
        private const double ShoulderStretch = 3.0;

        private const int PqLutSize = 4096;
        private const int OetfLutSize = 8192;

        // PQ code value (0..1) to linear light in units of the reference white.
        private static readonly float[] PqToLinear = BuildPqLut();
        // Linear light (0..1) to BT.709 encoded value (0..1).
        private static readonly float[] Bt709Oetf = BuildOetfLut();

        /// <summary>True when a P010 luma plane carries real 10-bit data (an 8-bit source widened to 16 bits has its low byte zero).</summary>
        public static bool LooksTenBit(byte[] lumaPlane, int rowBytes, int width, int height)
        {
            if (lumaPlane == null || width <= 0 || height <= 0)
            {
                return false;
            }

            var step = Math.Max(1, (width * height) / 4096);
            var checkedPixels = 0;
            for (var index = 0; index < width * height && checkedPixels < 8192; index += step, checkedPixels++)
            {
                var row = index / width;
                var column = index % width;
                var offset = row * rowBytes + column * 2;
                if (offset + 1 >= lumaPlane.Length)
                {
                    break;
                }

                // Little-endian word: the low byte of an 8-bit-sourced sample is always zero.
                if (lumaPlane[offset] != 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Converts one frame. <paramref name="lumaPlane"/> holds <paramref name="height"/> rows and
        /// <paramref name="chromaPlane"/> <c>height / 2</c> rows of interleaved Cb/Cr, each row
        /// <paramref name="rowBytes"/> bytes (two per sample). <paramref name="nv12"/> receives packed NV12.
        /// With <paramref name="toneMap"/> false the samples are only reduced to 8 bits.
        /// </summary>
        public static void ConvertToNv12(
            byte[] lumaPlane, byte[] chromaPlane, int rowBytes, int width, int height, byte[] nv12, bool toneMap)
        {
            if (!toneMap)
            {
                ShiftTo8Bit(lumaPlane, chromaPlane, rowBytes, width, height, nv12);
                return;
            }

            var pairs = height / 2;
            var uvOffset = width * height;
            // Leave cores free so the rest of the system (the game launcher, the desktop) stays responsive
            // while a clip is processed in the background.
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
            Parallel.For(0, pairs, options, pair =>
            {
                var row0 = pair * 2;
                var row1 = row0 + 1;
                var chromaRow = pair * rowBytes;
                for (var x = 0; x < width; x += 2)
                {
                    var cbWord = chromaRow + x * 2;
                    var cb = (chromaPlane[cbWord] | (chromaPlane[cbWord + 1] << 8)) >> 6;
                    var cr = (chromaPlane[cbWord + 2] | (chromaPlane[cbWord + 3] << 8)) >> 6;
                    var cbN = (cb - 512.0) / 896.0;
                    var crN = (cr - 512.0) / 896.0;

                    double sumR = 0, sumG = 0, sumB = 0;
                    for (var dy = 0; dy < 2; dy++)
                    {
                        var row = dy == 0 ? row0 : row1;
                        for (var dx = 0; dx < 2; dx++)
                        {
                            var yWord = row * rowBytes + (x + dx) * 2;
                            var y10 = (lumaPlane[yWord] | (lumaPlane[yWord + 1] << 8)) >> 6;
                            var yN = (y10 - 64.0) / 876.0;
                            ToSdrRgb(yN, cbN, crN, out var r, out var g, out var b);

                            var luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                            nv12[row * width + x + dx] = ClampByte(16.0 + 219.0 * luma);
                            sumR += r;
                            sumG += g;
                            sumB += b;
                        }
                    }

                    var avgR = sumR / 4.0;
                    var avgG = sumG / 4.0;
                    var avgB = sumB / 4.0;
                    var avgY = 0.2126 * avgR + 0.7152 * avgG + 0.0722 * avgB;
                    var outCb = (avgB - avgY) / 1.8556;
                    var outCr = (avgR - avgY) / 1.5748;
                    var uvIndex = uvOffset + pair * width + x;
                    nv12[uvIndex] = ClampByte(128.0 + 224.0 * outCb);
                    nv12[uvIndex + 1] = ClampByte(128.0 + 224.0 * outCr);
                }
            });
        }

        /// <summary>BT.2020 PQ Y'CbCr (normalised, limited range) to a BT.709 gamma-encoded RGB triple in 0..1.</summary>
        private static void ToSdrRgb(double y, double cb, double cr, out double r, out double g, out double b)
        {
            // BT.2020 non-constant-luminance matrix.
            var rp = Clamp01(y + 1.4746 * cr);
            var gp = Clamp01(y - 0.16455 * cb - 0.57135 * cr);
            var bp = Clamp01(y + 1.8814 * cb);

            // PQ to linear light, relative to the reference white.
            double rl = PqToLinear[(int)(rp * (PqLutSize - 1) + 0.5)];
            double gl = PqToLinear[(int)(gp * (PqLutSize - 1) + 0.5)];
            double bl = PqToLinear[(int)(bp * (PqLutSize - 1) + 0.5)];

            // Compress highlights by scaling all three channels with the luminance's shoulder, which
            // keeps the hue of a bright saturated colour.
            var lum = 0.2627 * rl + 0.6780 * gl + 0.0593 * bl;
            if (lum > 1e-6)
            {
                var scale = Shoulder(lum) / lum;
                rl *= scale;
                gl *= scale;
                bl *= scale;
            }

            // BT.2020 to BT.709 primaries.
            var r709 = 1.6605 * rl - 0.5876 * gl - 0.0728 * bl;
            var g709 = -0.1246 * rl + 1.1329 * gl - 0.0083 * bl;
            var b709 = -0.0182 * rl - 0.1006 * gl + 1.1187 * bl;

            r = Bt709Oetf[(int)(Clamp01(r709) * (OetfLutSize - 1) + 0.5)];
            g = Bt709Oetf[(int)(Clamp01(g709) * (OetfLutSize - 1) + 0.5)];
            b = Bt709Oetf[(int)(Clamp01(b709) * (OetfLutSize - 1) + 0.5)];
        }

        private static double Shoulder(double x)
        {
            if (x <= ShoulderKnee)
            {
                return x;
            }

            var room = 1.0 - ShoulderKnee;
            return ShoulderKnee + room * (1.0 - Math.Exp(-(x - ShoulderKnee) / (room * ShoulderStretch)));
        }

        private static void ShiftTo8Bit(
            byte[] lumaPlane, byte[] chromaPlane, int rowBytes, int width, int height, byte[] nv12)
        {
            for (var row = 0; row < height; row++)
            {
                var source = row * rowBytes;
                var destination = row * width;
                for (var x = 0; x < width; x++)
                {
                    nv12[destination + x] = lumaPlane[source + x * 2 + 1];
                }
            }

            var uvOffset = width * height;
            for (var row = 0; row < height / 2; row++)
            {
                var source = row * rowBytes;
                var destination = uvOffset + row * width;
                for (var x = 0; x < width; x++)
                {
                    nv12[destination + x] = chromaPlane[source + x * 2 + 1];
                }
            }
        }

        private static float[] BuildPqLut()
        {
            const double m1 = 0.1593017578125;
            const double m2 = 78.84375;
            const double c1 = 0.8359375;
            const double c2 = 18.8515625;
            const double c3 = 18.6875;

            var lut = new float[PqLutSize];
            for (var i = 0; i < PqLutSize; i++)
            {
                var e = i / (double)(PqLutSize - 1);
                var p = Math.Pow(e, 1.0 / m2);
                var numerator = Math.Max(p - c1, 0.0);
                var denominator = c2 - c3 * p;
                var nits = 10000.0 * Math.Pow(numerator / denominator, 1.0 / m1);
                lut[i] = (float)(nits / ReferenceWhiteNits);
            }

            return lut;
        }

        private static float[] BuildOetfLut()
        {
            var lut = new float[OetfLutSize];
            for (var i = 0; i < OetfLutSize; i++)
            {
                var l = i / (double)(OetfLutSize - 1);
                lut[i] = (float)(l < 0.018 ? 4.5 * l : 1.099 * Math.Pow(l, 0.45) - 0.099);
            }

            return lut;
        }

        private static double Clamp01(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

        private static byte ClampByte(double value) =>
            value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)(value + 0.5);
    }
}
