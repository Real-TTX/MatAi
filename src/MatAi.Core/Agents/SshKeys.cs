using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace MatAi.Core.Agents;

/// <summary>An SSH key as MatAi keeps it: the private key in OpenSSH's form, the public key's one line for <c>authorized_keys</c> and its fingerprint.</summary>
public sealed record SshKeyPair(string PrivateKey, string PublicKey, string Fingerprint);

/// <summary>
/// SSH keys: a new ed25519 pair (made with BouncyCastle and written in OpenSSH's own format, <c>openssh-key-v1</c>, without a passphrase: the vault encrypts it), and
/// the public key and fingerprint of an imported private key (OpenSSH, PEM or PuTTY, read by SSH.NET).
/// </summary>
public static class SshKeys
{
    private const string Ed25519 = "ssh-ed25519";

    /// <summary>A new ed25519 key pair; <paramref name="comment"/> ends the public key's line (<c>matai:web-1</c>).</summary>
    public static SshKeyPair Generate(string comment)
    {
        var secret = new Ed25519PrivateKeyParameters(new SecureRandom());
        var seed = secret.GetEncoded();
        var pub = secret.GeneratePublicKey().GetEncoded();

        var publicBlob = Blob(w => { w.String(Ed25519); w.Bytes(pub); });

        var check = RandomNumberGenerator.GetBytes(4);
        var privateSection = Blob(w =>
        {
            w.Raw(check);
            w.Raw(check);
            w.String(Ed25519);
            w.Bytes(pub);
            w.Bytes([.. seed, .. pub]);
            w.String(comment);
            // Padding 1, 2, 3 … to a multiple of 8 (the cipher "none" has blocks of 8).
            for (byte pad = 1; w.Length % 8 != 0; pad++)
            {
                w.Raw([pad]);
            }
        });

        var body = Blob(w =>
        {
            w.Raw(Encoding.ASCII.GetBytes("openssh-key-v1\0"));
            w.String("none");
            w.String("none");
            w.String(string.Empty);
            w.UInt32(1);
            w.Bytes(publicBlob);
            w.Bytes(privateSection);
        });

        var pem = new StringBuilder("-----BEGIN OPENSSH PRIVATE KEY-----\n");
        var base64 = Convert.ToBase64String(body);
        for (var i = 0; i < base64.Length; i += 70)
        {
            pem.Append(base64, i, Math.Min(70, base64.Length - i)).Append('\n');
        }

        pem.Append("-----END OPENSSH PRIVATE KEY-----\n");
        return new SshKeyPair(pem.ToString(), $"{Ed25519} {Convert.ToBase64String(publicBlob)} {comment}".TrimEnd(), Fingerprint(publicBlob));
    }

    /// <summary>
    /// Reads a private key someone pasted: its public key line and fingerprint, or why it cannot be used (not a key, a wrong passphrase). The key itself is kept
    /// as it was pasted (with its passphrase in the vault), so RSA, ECDSA and ed25519 in every format SSH.NET reads work.
    /// </summary>
    public static (SshKeyPair? Key, string? Error) Inspect(string privateKey, string? passphrase, string comment)
    {
        var text = Normalize(privateKey);
        if (text.Length == 0)
        {
            return (null, "Paste the private key.");
        }

        try
        {
            using var file = Open(text, passphrase);
            var algorithm = file.HostKeyAlgorithms.OfType<KeyHostAlgorithm>().FirstOrDefault();
            if (algorithm is null)
            {
                return (null, "This key has no public part SSH can use.");
            }

            var blob = algorithm.Data;
            return (new SshKeyPair(text, $"{algorithm.Name} {Convert.ToBase64String(blob)} {comment}".TrimEnd(), Fingerprint(blob)), null);
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or Renci.SshNet.Common.SshPassPhraseNullOrEmptyException or ArgumentException or FormatException or InvalidOperationException or NotSupportedException or CryptographicException)
        {
            return (null, string.IsNullOrEmpty(passphrase) && text.Contains("ENCRYPTED", StringComparison.Ordinal)
                ? "The key is protected by a passphrase: enter it below."
                : "This is not a private key MatAi can read (OpenSSH, PEM or PuTTY), or the passphrase is wrong.");
        }
    }

    /// <summary>The private key as SSH.NET opens it for a connection.</summary>
    public static PrivateKeyFile Open(string privateKey, string? passphrase)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(Normalize(privateKey)));
        return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
    }

    /// <summary>OpenSSH's fingerprint of a public key blob: <c>SHA256:</c> and the hash in Base64 without padding.</summary>
    public static string Fingerprint(byte[] publicBlob) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicBlob)).TrimEnd('=');

    /// <summary>Line ends as LF and no space around it (a key pasted from Windows or with a trailing blank still reads).</summary>
    public static string Normalize(string? key) => (key ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim() is { Length: > 0 } t ? t + "\n" : string.Empty;

    private static byte[] Blob(Action<SshWriter> write)
    {
        var writer = new SshWriter();
        write(writer);
        return writer.ToArray();
    }

    /// <summary>SSH's wire format: big-endian lengths before strings and byte strings.</summary>
    private sealed class SshWriter
    {
        private readonly MemoryStream _stream = new();

        public long Length => _stream.Length;

        public void Raw(byte[] bytes) => _stream.Write(bytes);

        public void UInt32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        public void Bytes(byte[] bytes)
        {
            UInt32((uint)bytes.Length);
            Raw(bytes);
        }

        public void String(string value) => Bytes(Encoding.UTF8.GetBytes(value));

        public byte[] ToArray() => _stream.ToArray();
    }
}
