using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Moonlight.Core.Http
{
    /// <summary>
    /// GameStream pairing: the user types the PIN shown here into the host, both sides prove they know it
    /// (AES key = SHA-256(salt + PIN)[0..16]) and exchange certificates. Port of moonlight-common-c's pairing flow,
    /// checked against Sunshine's nvhttp.cpp.
    /// </summary>
    public static class Pairing
    {
        public static string NewPin()
        {
            return RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
        }

        /// <summary>
        /// Drops this client's pending pairing on the host, if any. Sunshine (and its forks) give a PIN typed in the Web UI
        /// to the first pending pairing it holds, whoever made it: one left behind by a cancelled or interrupted attempt
        /// takes the next PIN, and the client that is really waiting never gets an answer. An out-of-order clientchallenge
        /// makes the host fail and forget the session ("Out of order call"; "Invalid uniqueid" when there was none).
        /// </summary>
        public static async Task AbortAsync(NvHttp http, string deviceName)
        {
            try
            {
                using var cts = new CancellationTokenSource(3000);
                await http.GetAsync(false, "pair",
                    $"devicename={Uri.EscapeDataString(deviceName)}&updateState=1&clientchallenge={new string('0', 32)}", cts.Token).ConfigureAwait(false);
                Log.Info("pair: pending pairing dropped on the host");
            }
            catch (Exception e)
            {
                // The usual answers are 400s: "Out of order call" when a pending pairing of ours was just dropped,
                // "Invalid uniqueid" when there was none.
                Log.Info(e.Message.Contains("Out of order") ? "pair: dropped a pending pairing of ours on the host"
                                                            : "pair: no pending pairing of ours on the host (" + e.Message + ")");
            }
        }

        /// <summary>Returns the host certificate to pin. The first request waits until the PIN is typed on the host.</summary>
        public static async Task<X509Certificate2> PairAsync(NvHttp http, string pin, string deviceName, CancellationToken ct)
        {
            var id = http.Identity;
            string common = $"devicename={Uri.EscapeDataString(deviceName)}&updateState=1";

            var salt = RandomBytes(16);
            var aesKey = SHA256.HashData(salt.Concat(Encoding.UTF8.GetBytes(pin)).ToArray()).Take(16).ToArray();
            using var aes = Aes.Create();
            aes.Key = aesKey;

            // A pairing of ours left half-way (the app closed while waiting) would keep its old salt on the host.
            await AbortAsync(http, deviceName).ConfigureAwait(false);

            // 1. getservercert: blocks until the PIN is entered on the host.
            Log.Info("pair: waiting for the PIN on the host");
            var r1 = await http.GetAsync(false, "pair",
                $"{common}&phrase=getservercert&salt={Hex.Encode(salt)}&clientcert={Hex.Encode(id.CertificatePem)}", ct, 0).ConfigureAwait(false);
            if (r1.Element("paired")?.Value != "1")
                throw new GameStreamException(0, "Pairing refused (another pairing in progress?)");
            string certHex = r1.Element("plaincert")?.Value;
            if (string.IsNullOrEmpty(certHex))
                throw new GameStreamException(0, "The host did not send its certificate");
            var serverCert = X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(Hex.Decode(certHex)));
            var serverSignature = Der.CertificateSignature(serverCert.RawData);

            try
            {
                // 2. clientchallenge: random 16 bytes, encrypted with the PIN key.
                var clientChallenge = RandomBytes(16);
                var r2 = await http.GetAsync(false, "pair",
                    $"{common}&clientchallenge={Hex.Encode(aes.EncryptEcb(clientChallenge, PaddingMode.None))}", ct).ConfigureAwait(false);
                Expect(r2);
                var challengeResponse = aes.DecryptEcb(Hex.Decode(r2.Element("challengeresponse").Value), PaddingMode.None);
                var serverResponseHash = challengeResponse.Take(32).ToArray();
                var serverChallenge = challengeResponse.Skip(32).Take(16).ToArray();

                // 3. serverchallengeresp: SHA-256(serverChallenge + our cert signature + our secret).
                var clientSecret = RandomBytes(16);
                var clientHash = SHA256.HashData(serverChallenge.Concat(id.CertificateSignature).Concat(clientSecret).ToArray());
                var r3 = await http.GetAsync(false, "pair",
                    $"{common}&serverchallengeresp={Hex.Encode(aes.EncryptEcb(clientHash, PaddingMode.None))}", ct).ConfigureAwait(false);
                Expect(r3);
                var pairingSecret = Hex.Decode(r3.Element("pairingsecret").Value);
                var serverSecret = pairingSecret.Take(16).ToArray();
                var serverSecretSignature = pairingSecret.Skip(16).ToArray();

                using (var serverKey = serverCert.GetRSAPublicKey())
                {
                    if (!serverKey.VerifyData(serverSecret, serverSecretSignature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                        throw new GameStreamException(0, "The host's pairing secret signature is invalid (MITM?)");
                }
                var expected = SHA256.HashData(clientChallenge.Concat(serverSignature).Concat(serverSecret).ToArray());
                if (!expected.SequenceEqual(serverResponseHash))
                    throw new GameStreamException(0, "Wrong PIN");

                // 4. clientpairingsecret: our secret + its signature.
                var signature = id.Key.SignData(clientSecret, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var r4 = await http.GetAsync(false, "pair",
                    $"{common}&clientpairingsecret={Hex.Encode(clientSecret.Concat(signature).ToArray())}", ct).ConfigureAwait(false);
                Expect(r4);

                // 5. pairchallenge over HTTPS proves the host now accepts our certificate.
                http.PinnedServerCertificate = serverCert;
                for (int attempt = 1; ; attempt++)
                {
                    // A fresh TLS client: one whose earlier handshake was refused (not paired yet) can keep failing.
                    http.ResetHttps();
                    try
                    {
                        Expect(await http.GetAsync(true, "pair", $"{common}&phrase=pairchallenge", ct).ConfigureAwait(false));
                        break;
                    }
                    catch (System.Net.Http.HttpRequestException e) when (attempt < 3)
                    {
                        Log.Warn($"pair: pairchallenge attempt {attempt} failed ({e.Message}); retrying");
                        await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                }
                Log.Info("pair: paired");
                return serverCert;
            }
            catch
            {
                await http.UnpairAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        static void Expect(System.Xml.Linq.XElement root)
        {
            if (root.Element("paired")?.Value != "1") throw new GameStreamException(0, "Pairing failed (wrong PIN?)");
        }

        static byte[] RandomBytes(int n)
        {
            var b = new byte[n];
            RandomNumberGenerator.Fill(b);
            return b;
        }
    }
}
