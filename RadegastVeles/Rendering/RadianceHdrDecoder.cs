/*
 * Radegast Metaverse Client
 * Copyright (c) 2026, Sjofn LLC
 * All rights reserved.
 *
 * Radegast is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Lesser General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */

// Minimal decoder for the Radiance ".hdr"/".pic" RGBE picture format -- the format almost every
// downloadable equirectangular HDRI (Poly Haven, HDRI Haven, etc.) ships in, and the format
// used for "HDRI Local Preview" support upstream (OpenEXR there -- see VkHdriTexture's own note
// on why this port picks Radiance .hdr instead). Supports the common "new" per-scanline RLE
// encoding and flat/uncompressed scanlines, which covers the overwhelming majority of files
// actually distributed today. Does NOT support: the old pre-1991 RLE variant (a pixel value of
// exactly (1,1,1,E) as a run marker), or bottom-up/right-to-left orientation lines (anything
// other than "-Y H +X W") -- both are rare enough in modern files that failing with a clear
// exception beats silently misreading the image.

using System;
using System.IO;
using System.Text;

namespace Radegast.Veles.Rendering;

public static class RadianceHdrDecoder
{
    public readonly record struct Result(int Width, int Height, float[] Rgb);

    public static Result Decode(Stream stream)
    {
        // ── Header: ASCII lines up to the first blank line ──────────────────────────────
        // "FORMAT=32-bit_rle_rgbe" is the only line this cares about (and only to reject an
        // unexpected format up front); everything else (#comments, EXPOSURE=, SOFTWARE=, etc.)
        // is skipped.
        string? line;
        bool sawMagic = false;
        while ((line = ReadLine(stream)) != null)
        {
            if (line.Length == 0) break; // blank line ends the header
            if (line.StartsWith("#?")) { sawMagic = true; continue; }
            if (line.StartsWith("FORMAT=") && !line.Contains("32-bit_rle_rgbe"))
                throw new NotSupportedException($"Unsupported Radiance picture FORMAT: {line}");
        }
        if (!sawMagic)
            throw new InvalidDataException("Not a Radiance (.hdr) picture -- missing #? magic line.");

        // ── Resolution line ───────────────────────────────────────────────────────────
        string resLine = ReadLine(stream) ?? throw new InvalidDataException("Truncated .hdr: missing resolution line.");
        var parts = resLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || parts[0] != "-Y" || parts[2] != "+X")
            throw new NotSupportedException(
                $"Unsupported .hdr orientation '{resLine}' -- only top-down/left-right ('-Y H +X W') images are supported.");
        int height = int.Parse(parts[1]);
        int width = int.Parse(parts[3]);
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"Invalid .hdr resolution {width}x{height}.");

        var rgb = new float[width * height * 3];
        var scanline = new byte[width * 4];

        for (int y = 0; y < height; y++)
        {
            ReadScanline(stream, scanline, width);
            int rowBase = y * width * 3;
            for (int x = 0; x < width; x++)
            {
                byte r = scanline[x * 4 + 0], g = scanline[x * 4 + 1], b = scanline[x * 4 + 2], e = scanline[x * 4 + 3];
                // Standard RGBE decode: f = 2^(e - 128 - 8). Zero exponent means a zero pixel
                // regardless of the mantissa bytes (2^-136 against a byte value would otherwise
                // still round to a tiny non-zero float).
                float f = e == 0 ? 0f : MathF.Pow(2f, e - 136);
                int o = rowBase + x * 3;
                rgb[o + 0] = r * f;
                rgb[o + 1] = g * f;
                rgb[o + 2] = b * f;
            }
        }
        return new Result(width, height, rgb);
    }

    // Reads one scanline into `dst` (width*4 bytes, RGBE interleaved). Detects the new-format
    // RLE marker (2,2,hi,lo with hi*256+lo==width) vs. a flat/uncompressed row. Per the format's
    // own convention, new-format RLE is only ever used for 8 <= width <= 0x7fff; outside that
    // range a scanline is always flat.
    private static void ReadScanline(Stream s, byte[] dst, int width)
    {
        if (width < 8 || width > 0x7fff)
        {
            ReadFlat(s, dst, width, startIndex: 0);
            return;
        }

        int b0 = ReadByteStrict(s), b1 = ReadByteStrict(s), b2 = ReadByteStrict(s), b3 = ReadByteStrict(s);
        if (b0 == 2 && b1 == 2 && ((b2 << 8) | b3) == width)
        {
            // New-format RLE: 4 separate per-channel planes (R, G, B, E in that order), each
            // its own independent RLE stream across the full scanline width.
            for (int channel = 0; channel < 4; channel++)
            {
                int x = 0;
                while (x < width)
                {
                    int count = ReadByteStrict(s);
                    if (count > 128)
                    {
                        count -= 128;
                        byte value = (byte)ReadByteStrict(s);
                        for (int i = 0; i < count; i++) dst[(x++) * 4 + channel] = value;
                    }
                    else
                    {
                        for (int i = 0; i < count; i++) dst[(x++) * 4 + channel] = (byte)ReadByteStrict(s);
                    }
                }
            }
        }
        else
        {
            // Not the new-RLE marker -- these 4 bytes are actually this row's first pixel
            // (flat/uncompressed scanline). An old-style RLE run marker (pixel == (1,1,1,E))
            // would also fail this check and be misread as a literal first pixel -- see this
            // class's own header note on why that variant isn't handled.
            dst[0] = (byte)b0; dst[1] = (byte)b1; dst[2] = (byte)b2; dst[3] = (byte)b3;
            ReadFlat(s, dst, width, startIndex: 1);
        }
    }

    private static void ReadFlat(Stream s, byte[] dst, int width, int startIndex)
    {
        for (int x = startIndex; x < width; x++)
        {
            dst[x * 4 + 0] = (byte)ReadByteStrict(s);
            dst[x * 4 + 1] = (byte)ReadByteStrict(s);
            dst[x * 4 + 2] = (byte)ReadByteStrict(s);
            dst[x * 4 + 3] = (byte)ReadByteStrict(s);
        }
    }

    private static int ReadByteStrict(Stream s)
    {
        int b = s.ReadByte();
        if (b < 0) throw new EndOfStreamException("Truncated .hdr pixel data.");
        return b;
    }

    // ASCII line reader (LF or CRLF) -- the header is never binary, so byte-at-a-time via
    // Stream.ReadByte is fine; the caller is expected to hand this a buffered stream.
    private static string? ReadLine(Stream s)
    {
        var sb = new StringBuilder();
        int b;
        bool any = false;
        while ((b = s.ReadByte()) >= 0)
        {
            any = true;
            if (b == '\n') return sb.ToString();
            if (b != '\r') sb.Append((char)b);
        }
        return any ? sb.ToString() : null;
    }
}
