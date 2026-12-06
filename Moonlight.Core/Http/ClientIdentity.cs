using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Moonlight.Core.Http
{
    /// <summary>
    /// The client certificate and key GameStream hosts pair with. Generated once and kept in the app's data folder:
    /// the host recognises a paired client by this certificate.
    /// </summary>
    public sealed class ClientIdentity
    {
        public X509Certificate2 Certificate { get; private set; }
        public RSA Key { get; private set; }
        /// <summary>The certificate as PEM text bytes: what /pair sends (hex encoded) as clientcert.</summary>
        public byte[] CertificatePem { get; private set; }
        public byte[] CertificateSignature { get; private set; }
        public string UniqueId { get; private set; }

        public static ClientIdentity LoadOrCreate(string folder)
        {
            Directory.CreateDirectory(folder);
            string certPath = Path.Combine(folder, "client.crt");
            string keyPath = Path.Combine(folder, "client.key");
            string idPath = Path.Combine(folder, "uniqueid.txt");

            if (!File.Exists(certPath) || !File.Exists(keyPath) || !File.Exists(idPath))
            {
                Log.Info("identity: generating a new client certificate (RSA 2048)");
                using var rsa = RSA.Create(2048);
                var request = new CertificateRequest("CN=NVIDIA GameStream Client", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var now = DateTimeOffset.UtcNow;
                using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
                File.WriteAllText(certPath, new string(PemEncoding.Write("CERTIFICATE", cert.RawData)));
                File.WriteAllText(keyPath, new string(PemEncoding.Write("PRIVATE KEY", rsa.ExportPkcs8PrivateKey())));
                var id = new byte[8];
                RandomNumberGenerator.Fill(id);
                File.WriteAllText(idPath, Hex.Encode(id).ToUpperInvariant());
            }

            var identity = new ClientIdentity();
            string certPem = File.ReadAllText(certPath);
            string keyPem = File.ReadAllText(keyPath);
            // The private key is read once and attached to the certificate. On the TV each import of the key costs
            // about 0.75 s, even warm (OpenSSL checks it), and CreateFromPem plus a PKCS#12 round trip read it four
            // times: 3.5 s at every start. This way takes 1.7 s (measured on 2026-12-04), and TLS client
            // authentication with the result works there.
            identity.Key = RSA.Create();
            identity.Key.ImportFromPem(keyPem);
            var pem = PemEncoding.Find(certPem);
            using (var publicOnly = new X509Certificate2(Convert.FromBase64String(certPem[pem.Base64Data])))
            {
                var withKey = publicOnly.CopyWithPrivateKey(identity.Key);
                if (OperatingSystem.IsWindows())
                {
                    // SChannel refuses ephemeral keys for client authentication: round trip through PKCS#12.
                    using (withKey) identity.Certificate = new X509Certificate2(withKey.Export(X509ContentType.Pkcs12));
                }
                else
                {
                    identity.Certificate = withKey;
                }
            }
            identity.CertificatePem = System.Text.Encoding.ASCII.GetBytes(certPem);
            identity.CertificateSignature = Der.CertificateSignature(identity.Certificate.RawData);
            identity.UniqueId = File.ReadAllText(idPath).Trim();
            return identity;
        }
    }
}
