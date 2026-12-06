using System;

namespace Moonlight.Core.Video
{
    /// <summary>
    /// Reed-Solomon erasure decoding over GF(2^8) (polynomial 0x11D), compatible with nanors, which Sunshine uses for
    /// video FEC: systematic code whose parity row j, column i is inv((parityShards + i) XOR j) (a Cauchy matrix).
    /// Decoding inverts the rows of the shards we have, so any dataShards of the dataShards+parityShards recover the data.
    /// </summary>
    public static class ReedSolomon
    {
        static readonly byte[] Exp = new byte[512];
        static readonly byte[] LogTable = new byte[256];
        static readonly byte[] Inv = new byte[256];

        static ReedSolomon()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                Exp[i] = (byte)x;
                LogTable[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0) x ^= 0x11D;
            }
            for (int i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
            Inv[0] = 0;
            for (int i = 1; i < 256; i++) Inv[i] = Exp[255 - LogTable[i]];
        }

        static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[LogTable[a] + LogTable[b]];

        /// <summary>Encoding matrix row for shard index r (identity for data shards, Cauchy row for parity).</summary>
        static void Row(int r, int dataShards, int parityShards, byte[] row)
        {
            if (r < dataShards)
            {
                Array.Clear(row, 0, dataShards);
                row[r] = 1;
            }
            else
            {
                int j = r - dataShards;
                for (int i = 0; i < dataShards; i++) row[i] = Inv[(parityShards + i) ^ j];
            }
        }

        /// <summary>
        /// Recovers missing data shards in place. shards[i] is null when missing; present shards must all be
        /// blockSize long. Missing data shards are allocated. Returns false when fewer than dataShards are present.
        /// </summary>
        public static bool Reconstruct(byte[][] shards, int dataShards, int parityShards, int blockSize)
        {
            int total = dataShards + parityShards;
            int missingData = 0;
            for (int i = 0; i < dataShards; i++) if (shards[i] == null) missingData++;
            if (missingData == 0) return true;

            // Pick dataShards present shards (prefer data shards).
            var use = new int[dataShards];
            int n = 0;
            for (int i = 0; i < total && n < dataShards; i++) if (shards[i] != null) use[n++] = i;
            if (n < dataShards) return false;

            // Matrix M (dataShards x dataShards) of the chosen rows; invert with Gauss-Jordan.
            var m = new byte[dataShards, dataShards];
            var inv = new byte[dataShards, dataShards];
            var row = new byte[dataShards];
            for (int r = 0; r < dataShards; r++)
            {
                Row(use[r], dataShards, parityShards, row);
                for (int c = 0; c < dataShards; c++) m[r, c] = row[c];
                inv[r, r] = 1;
            }
            for (int col = 0; col < dataShards; col++)
            {
                int pivot = col;
                while (pivot < dataShards && m[pivot, col] == 0) pivot++;
                if (pivot == dataShards) return false;
                if (pivot != col)
                {
                    for (int c = 0; c < dataShards; c++)
                    {
                        (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
                        (inv[col, c], inv[pivot, c]) = (inv[pivot, c], inv[col, c]);
                    }
                }
                byte scale = Inv[m[col, col]];
                if (scale != 1)
                {
                    for (int c = 0; c < dataShards; c++)
                    {
                        m[col, c] = Mul(m[col, c], scale);
                        inv[col, c] = Mul(inv[col, c], scale);
                    }
                }
                for (int r = 0; r < dataShards; r++)
                {
                    if (r == col || m[r, col] == 0) continue;
                    byte f = m[r, col];
                    for (int c = 0; c < dataShards; c++)
                    {
                        m[r, c] ^= Mul(f, m[col, c]);
                        inv[r, c] ^= Mul(f, inv[col, c]);
                    }
                }
            }

            // data[i] = sum_k inv[i, k] * received[use[k]] for each missing data shard i.
            var sources = new byte[dataShards][];
            for (int k = 0; k < dataShards; k++) sources[k] = shards[use[k]];
            for (int i = 0; i < dataShards; i++)
            {
                if (shards[i] != null) continue;
                var output = new byte[blockSize];
                for (int k = 0; k < dataShards; k++)
                {
                    byte coef = inv[i, k];
                    if (coef == 0) continue;
                    var src = sources[k];
                    if (coef == 1)
                    {
                        for (int b = 0; b < blockSize; b++) output[b] ^= src[b];
                    }
                    else
                    {
                        int logCoef = LogTable[coef];
                        for (int b = 0; b < blockSize; b++)
                        {
                            byte s = src[b];
                            if (s != 0) output[b] ^= Exp[logCoef + LogTable[s]];
                        }
                    }
                }
                shards[i] = output;
            }
            return true;
        }

        /// <summary>Computes parity shards (used by the self-test to check compatibility with the decoder).</summary>
        public static void Encode(byte[][] shards, int dataShards, int parityShards, int blockSize)
        {
            for (int j = 0; j < parityShards; j++)
            {
                var parity = shards[dataShards + j] = new byte[blockSize];
                for (int i = 0; i < dataShards; i++)
                {
                    byte coef = Inv[(parityShards + i) ^ j];
                    for (int b = 0; b < blockSize; b++) parity[b] ^= Mul(coef, shards[i][b]);
                }
            }
        }
    }
}
