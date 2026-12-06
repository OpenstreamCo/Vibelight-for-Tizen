using System;

namespace Moonlight.Core.Video
{
    /// <summary>
    /// Adds a VUI bitstream_restriction with max_num_reorder_frames = 0 to an H.264 SPS that lacks one, so a hardware
    /// decoder does not hold frames back for the largest reorder delay of the level before it outputs the first one.
    /// Port of h264_sps.c from WMP/moonlight-tizen50-core (GPLv3); parse order from H.264 7.3.2.1.1 and E.1.1.
    /// </summary>
    public static class H264Sps
    {
        public enum Result { Error = -1, Kept = 0, Added = 1 }

        public struct Info
        {
            public int Profile, Level, RefFrames, PocType;
            public int Width, Height;           // after the frame cropping (4:2:0)
            public bool Vui, Restriction;
            public int Reorder, DecBuffering;   // original values, valid when Restriction is true
            public int CutBit;                   // bit position (after the NAL header) where the new fields go
            public override string ToString() =>
                $"{Width}x{Height} profile {Profile} level {Level} refs {RefFrames} poc {PocType} vui {Vui} restriction {Restriction}" +
                (Restriction ? $" reorder {Reorder} dec_buf {DecBuffering}" : "");
        }

        public const int MaxInput = 256;
        public const int Extra = 32;   // the patched NAL is at most this much longer

        sealed class BitReader
        {
            readonly byte[] _d; readonly int _n;
            public int Pos; public bool Err;
            public BitReader(byte[] d, int bytes) { _d = d; _n = bytes * 8; }
            public int Bits => _n;
            public uint U(int bits)
            {
                uint v = 0;
                for (int i = 0; i < bits; i++)
                {
                    if (Pos >= _n) { Err = true; return 0; }
                    v = (v << 1) | (uint)((_d[Pos >> 3] >> (7 - (Pos & 7))) & 1);
                    Pos++;
                }
                return v;
            }
            public uint Ue()
            {
                int lz = 0;
                while (U(1) == 0) { if (Err || ++lz > 31) { Err = true; return 0; } }
                return lz == 0 ? 0 : ((1u << lz) - 1u) + U(lz);
            }
            public uint UeMax(uint max) { uint v = Ue(); if (v > max) Err = true; return Err ? 0 : v; }
            public void Skip(int bits) => U(bits);
        }

        sealed class BitWriter
        {
            readonly byte[] _d; public int Pos; public bool Err;
            public BitWriter(byte[] d) { _d = d; }
            public void Bit(uint b)
            {
                if (Pos >= _d.Length * 8) { Err = true; return; }
                if (b != 0) _d[Pos >> 3] |= (byte)(0x80 >> (Pos & 7)); else _d[Pos >> 3] &= (byte)~(0x80 >> (Pos & 7));
                Pos++;
            }
            public void U(uint v, int bits) { for (int i = bits - 1; i >= 0; i--) Bit((v >> i) & 1); }
            public void Ue(uint v)
            {
                uint x = v + 1; int k = 0;
                while ((x >> k) > 1) k++;
                U(0, k); U(x, k + 1);
            }
        }

        static void Hrd(BitReader r)
        {
            uint cnt = r.UeMax(31);
            r.Skip(8);
            for (uint i = 0; i <= cnt && !r.Err; i++) { r.Ue(); r.Ue(); r.Skip(1); }
            r.Skip(20);
        }

        static bool IsHigh(uint p) =>
            p == 100 || p == 110 || p == 122 || p == 244 || p == 44 || p == 83 || p == 86 || p == 118 ||
            p == 128 || p == 138 || p == 139 || p == 134 || p == 135;

        /// <summary>
        /// in: one Annex B SPS NAL (start code, header, escaped payload). Added: patched holds the whole new NAL.
        /// Kept: the SPS already has a restriction. Error: any doubt; use the original.
        /// </summary>
        public static Result Patch(ReadOnlySpan<byte> input, out byte[] patched, out Info info)
        {
            patched = null;
            info = default;
            if (input.Length > MaxInput) return Result.Error;
            int sc;
            if (input.Length >= 4 && input[0] == 0 && input[1] == 0 && input[2] == 1) sc = 3;
            else if (input.Length >= 5 && input[0] == 0 && input[1] == 0 && input[2] == 0 && input[3] == 1) sc = 4;
            else return Result.Error;
            byte hdr = input[sc];
            if ((hdr & 0x80) != 0 || (hdr & 0x1f) != 7) return Result.Error;

            // Remove the emulation prevention bytes.
            var rb = new byte[MaxInput];
            int n = 0, zeros = 0;
            for (int i = sc + 1; i < input.Length; i++)
            {
                if (zeros >= 2 && input[i] == 3) { zeros = 0; continue; }
                zeros = input[i] != 0 ? 0 : zeros + 1;
                rb[n++] = input[i];
            }
            var r = new BitReader(rb, n);

            uint profile = r.U(8); r.Skip(8); uint level = r.U(8);
            r.UeMax(31);
            if (IsHigh(profile))
            {
                if (r.UeMax(3) == 3) r.Skip(1);
                r.UeMax(6); r.UeMax(6); r.Skip(1);
                if (r.U(1) != 0) return Result.Error;   // scaling lists: not parsed
            }
            r.UeMax(12);
            uint poc = r.UeMax(2);
            if (poc == 0) r.UeMax(12);
            else if (poc == 1)
            {
                r.Skip(1); r.Ue(); r.Ue();
                uint c = r.UeMax(255);
                for (uint i = 0; i < c && !r.Err; i++) r.Ue();
            }
            uint refs = r.UeMax(16);
            r.Skip(1);
            uint widthMbs = r.UeMax(8191) + 1, heightUnits = r.UeMax(8191) + 1;
            uint frameMbsOnly = r.U(1);
            if (frameMbsOnly == 0) r.Skip(1);   // mb_adaptive_frame_field_flag
            r.Skip(1);
            uint cropL = 0, cropR = 0, cropT = 0, cropB = 0;
            if (r.U(1) != 0) { cropL = r.Ue(); cropR = r.Ue(); cropT = r.Ue(); cropB = r.Ue(); }   // frame cropping
            info.Width = (int)(widthMbs * 16 - 2 * (cropL + cropR));
            info.Height = (int)(heightUnits * 16 * (2 - frameMbsOnly) - 2 * (2 - frameMbsOnly) * (cropT + cropB));
            info.Profile = (int)profile; info.Level = (int)level; info.RefFrames = (int)refs; info.PocType = (int)poc;
            if (r.Err) return Result.Error;

            int cut = r.Pos;   // vui_parameters_present_flag
            info.CutBit = cut;
            info.Vui = r.U(1) != 0;
            if (r.Err) return Result.Error;
            if (info.Vui)
            {
                if (r.U(1) != 0 && r.U(8) == 255) r.Skip(32);   // aspect ratio; idc 255 = extended SAR
                if (r.U(1) != 0) r.Skip(1);                      // overscan
                if (r.U(1) != 0) { r.Skip(4); if (r.U(1) != 0) r.Skip(24); }   // video signal type, colour description
                if (r.U(1) != 0) { r.Ue(); r.Ue(); }             // chroma location
                if (r.U(1) != 0) r.Skip(65);                     // timing info
                uint nal = r.U(1); if (nal != 0) Hrd(r);
                uint vcl = r.U(1); if (vcl != 0) Hrd(r);
                if (nal != 0 || vcl != 0) r.Skip(1);             // low_delay_hrd_flag
                r.Skip(1);                                       // pic_struct_present_flag
                cut = r.Pos;                                     // bitstream_restriction_flag
                info.CutBit = cut;
                info.Restriction = r.U(1) != 0;
                if (r.Err) return Result.Error;
                if (info.Restriction)
                {
                    r.Skip(1); r.Ue(); r.Ue(); r.Ue(); r.Ue();
                    uint ro = r.Ue(), db = r.Ue();
                    if (r.Err || ro > int.MaxValue || db > int.MaxValue) return Result.Error;
                    info.Reorder = (int)ro; info.DecBuffering = (int)db;
                    return Result.Kept;
                }
            }
            // The rest must be rbsp_trailing_bits (a 1, then zeros); anything else means the parse went wrong.
            if (r.U(1) != 1) return Result.Error;
            while (r.Pos < r.Bits) if (r.U(1) != 0) return Result.Error;
            if (r.Err) return Result.Error;

            // Bits [0, cut) as they are, then the new fields.
            var wb = new byte[MaxInput + 16];
            var w = new BitWriter(wb);
            for (int i = 0; i < cut; i++) w.Bit((uint)((rb[i >> 3] >> (7 - (i & 7))) & 1));
            w.Bit(1);                         // vui_parameters_present_flag, or the restriction flag we cut at
            if (!info.Vui)
            {
                w.U(0, 8);                    // no aspect, overscan, signal, chroma, timing, nal_hrd, vcl_hrd, pic_struct
                w.Bit(1);                     // bitstream_restriction_flag
            }
            w.Bit(1); w.Ue(2); w.Ue(1); w.Ue(16); w.Ue(16);   // the values the spec infers when absent
            w.Ue(0); w.Ue(refs > 1 ? refs : 1);                // max_num_reorder_frames, max_dec_frame_buffering
            w.Bit(1);                                          // rbsp_trailing_bits
            while ((w.Pos & 7) != 0) w.Bit(0);
            if (w.Err) return Result.Error;

            // Escape again behind the original start code and header.
            int wn = w.Pos / 8;
            var output = new byte[input.Length + Extra];
            int o = 0;
            for (int i = 0; i <= sc; i++) output[o++] = input[i];
            zeros = 0;
            for (int i = 0; i < wn; i++)
            {
                if (zeros >= 2 && wb[i] <= 3)
                {
                    if (o >= output.Length) return Result.Error;
                    output[o++] = 3; zeros = 0;
                }
                if (o >= output.Length) return Result.Error;
                output[o++] = wb[i];
                zeros = wb[i] != 0 ? 0 : zeros + 1;
            }
            patched = output.AsSpan(0, o).ToArray();
            return Result.Added;
        }

        /// <summary>For the self-test: the same SPS with its bitstream restriction removed (needs Info.CutBit from Patch).</summary>
        public static byte[] WithoutRestriction(ReadOnlySpan<byte> input, int cutBit)
        {
            int sc = input[2] == 1 ? 3 : 4;
            var rb = new byte[MaxInput];
            int n = 0, zeros = 0;
            for (int i = sc + 1; i < input.Length; i++)
            {
                if (zeros >= 2 && input[i] == 3) { zeros = 0; continue; }
                zeros = input[i] != 0 ? 0 : zeros + 1;
                rb[n++] = input[i];
            }
            var wb = new byte[MaxInput];
            var w = new BitWriter(wb);
            for (int i = 0; i < cutBit; i++) w.Bit((uint)((rb[i >> 3] >> (7 - (i & 7))) & 1));
            w.Bit(0);   // bitstream_restriction_flag
            w.Bit(1);
            while ((w.Pos & 7) != 0) w.Bit(0);
            var output = new System.Collections.Generic.List<byte>();
            for (int i = 0; i <= sc; i++) output.Add(input[i]);
            zeros = 0;
            for (int i = 0; i < w.Pos / 8; i++)
            {
                if (zeros >= 2 && wb[i] <= 3) { output.Add(3); zeros = 0; }
                output.Add(wb[i]);
                zeros = wb[i] != 0 ? 0 : zeros + 1;
            }
            return output.ToArray();
        }

        /// <summary>
        /// Patches the SPS of an Annex B access unit when it has one. Returns the frame unchanged (same array) when there
        /// is no SPS or nothing to add; otherwise a new array.
        /// </summary>
        public static byte[] PatchFrame(byte[] frame, ref int length, out Result result, out Info info)
        {
            result = Result.Kept;
            info = default;
            int spsStart = -1, spsEnd = length;
            for (int i = 0; i + 3 < length; i++)
            {
                if (frame[i] != 0 || frame[i + 1] != 0) continue;
                int sc = frame[i + 2] == 1 ? 3 : (frame[i + 2] == 0 && i + 4 < length && frame[i + 3] == 1 ? 4 : 0);
                if (sc == 0) continue;
                if (spsStart >= 0) { spsEnd = i; break; }
                if ((frame[i + sc] & 0x1f) == 7) spsStart = i;
                i += sc - 1;
            }
            if (spsStart < 0) return frame;
            // Trailing zero bytes before the next start code belong to it (00 00 00 01).
            result = Patch(frame.AsSpan(spsStart, spsEnd - spsStart), out var patched, out info);
            if (result != Result.Added) return frame;
            var output = new byte[length - (spsEnd - spsStart) + patched.Length];
            Buffer.BlockCopy(frame, 0, output, 0, spsStart);
            Buffer.BlockCopy(patched, 0, output, spsStart, patched.Length);
            Buffer.BlockCopy(frame, spsEnd, output, spsStart + patched.Length, length - spsEnd);
            length = output.Length;
            return output;
        }
    }
}
