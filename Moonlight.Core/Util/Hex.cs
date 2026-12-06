using System;
using System.Text;

namespace Moonlight.Core
{
    public static class Hex
    {
        public static string Encode(ReadOnlySpan<byte> data)
        {
            var sb = new StringBuilder(data.Length * 2);
            foreach (var b in data) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static byte[] Decode(string hex)
        {
            if (hex == null || hex.Length % 2 != 0) throw new FormatException("Bad hex string");
            var result = new byte[hex.Length / 2];
            for (int i = 0; i < result.Length; i++)
                result[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return result;
        }
    }

    /// <summary>Just enough DER to pull the signature out of an X.509 certificate (GameStream pairing hashes it).</summary>
    public static class Der
    {
        /// <summary>Returns the signatureValue BIT STRING contents (without the unused-bits byte).</summary>
        public static byte[] CertificateSignature(byte[] der)
        {
            int pos = 0;
            ReadHeader(der, ref pos, 0x30, out int certLen);      // Certificate SEQUENCE
            int certEnd = pos + certLen;
            Skip(der, ref pos);                                     // tbsCertificate
            Skip(der, ref pos);                                     // signatureAlgorithm
            ReadHeader(der, ref pos, 0x03, out int bitLen);       // signatureValue BIT STRING
            if (pos + bitLen > certEnd || bitLen < 1) throw new FormatException("Bad certificate signature");
            var sig = new byte[bitLen - 1];
            Buffer.BlockCopy(der, pos + 1, sig, 0, sig.Length);
            return sig;
        }

        static void ReadHeader(byte[] d, ref int pos, int expectedTag, out int length)
        {
            if (d[pos] != expectedTag) throw new FormatException($"DER tag {d[pos]:x2}, expected {expectedTag:x2}");
            pos++;
            length = ReadLength(d, ref pos);
        }

        static void Skip(byte[] d, ref int pos)
        {
            pos++; // tag
            int len = ReadLength(d, ref pos);
            pos += len;
        }

        static int ReadLength(byte[] d, ref int pos)
        {
            int first = d[pos++];
            if (first < 0x80) return first;
            int count = first & 0x7f;
            if (count == 0 || count > 4) throw new FormatException("Bad DER length");
            int len = 0;
            for (int i = 0; i < count; i++) len = (len << 8) | d[pos++];
            return len;
        }
    }
}
