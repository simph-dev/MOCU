using System;
using System.Security.Cryptography;
using System.Text;

namespace Simph.MoogProbe
{
    /// <summary>
    /// One calibration file the rig setup uses: which one, where it was read
    /// from, and a fingerprint of its content, so that a run's log can say
    /// exactly which measured numbers it ran with.
    /// </summary>
    public sealed class CalibrationFile
    {
        public CalibrationFile(string kind, string id, string path, string contentSha256)
        {
            Kind = kind;
            Id = id;
            Path = path;
            ContentSha256 = contentSha256;
        }

        /// <summary>The setup's name for what it calibrates: "drive" or "legs".</summary>
        public string Kind { get; }

        /// <summary>The calibration's own id, which is also its file name.</summary>
        public string Id { get; }

        public string Path { get; }

        /// <summary>See <see cref="Fingerprint"/>.</summary>
        public string ContentSha256 { get; }

        /// <summary>
        /// SHA-256 of the text with carriage returns removed, in lower-case hex.
        /// Without them, because git may check a file out with CRLF on one
        /// machine and LF on another: the same calibration must give the same
        /// fingerprint on both.
        /// </summary>
        public static string Fingerprint(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text.Replace("\r", ""));

            using var sha = SHA256.Create();
            var hex = new StringBuilder(64);
            foreach (byte b in sha.ComputeHash(bytes))
                hex.Append(b.ToString("x2"));

            return hex.ToString();
        }

        public override string ToString() => $"{Kind} {Id} (sha256 {ContentSha256.Substring(0, 12)})";
    }
}
