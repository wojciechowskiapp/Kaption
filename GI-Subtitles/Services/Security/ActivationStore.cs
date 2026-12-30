using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// activation.dat holds DPAPI-protected JSON for the current Windows user.
    /// </summary>
    public sealed class ActivationData
    {
        [JsonPropertyName("user_id")]
        public string UserId { get; set; }

        [JsonPropertyName("email")]
        public string Email { get; set; }

        /// <summary>The base tier records permanent flags only.</summary>
        [JsonPropertyName("tier")]
        public string Tier { get; set; }

        /// <summary>
        /// Display the highest active grant or base tier. The server must authorize downloads and cloud calls
        /// because local tier values can be altered.
        /// </summary>
        [JsonPropertyName("effective_tier")]
        public string EffectiveTier { get; set; }

        /// <summary>Display-only expiry in Unix seconds. Null means no paid grant.</summary>
        [JsonPropertyName("paid_until")]
        public long? PaidUntilUnix { get; set; }

        [JsonIgnore]
        public DateTime? PaidUntilUtc =>
            PaidUntilUnix.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(PaidUntilUnix.Value).UtcDateTime
                : (DateTime?)null;

        [JsonPropertyName("device_session_jwt")]
        public string DeviceSessionJwt { get; set; }

        /// <summary>
        /// The server supplies this per-user component for user and machine binding.
        /// </summary>
        [JsonPropertyName("user_key_component")]
        public byte[] UserKeyComponent { get; set; }

        /// <summary>
        /// Activation supplies the shared 32-byte R2 key.
        /// Remove distribution encryption before binding files to this PC.
        /// </summary>
        [JsonPropertyName("distribution_key")]
        public byte[] DistributionKey { get; set; }

        [JsonPropertyName("activation_id")]
        public string ActivationId { get; set; }

        /// <summary>Unix timestamp (seconds) when the server says this session expires.</summary>
        [JsonPropertyName("expires_at")]
        public long ExpiresAtUnix { get; set; }

        /// <summary>When we received this activation (local UTC clock).</summary>
        [JsonPropertyName("stored_at")]
        public DateTime StoredAtUtc { get; set; }

        [JsonIgnore]
        public DateTime ExpiresAtUtc => DateTimeOffset.FromUnixTimeSeconds(ExpiresAtUnix).UtcDateTime;

        // Combine the 32-byte device secret with the fingerprint to derive AES and HMAC keys.
        // Persist only under DPAPI and never log the bytes.

        [JsonPropertyName("device_file_protection_secret")]
        public byte[] DeviceFileProtectionSecret { get; set; }

        /// <summary>Unix timestamp (ms) when the server issued the secret.</summary>
        [JsonPropertyName("device_file_protection_issued_at_ms")]
        public long? DeviceFileProtectionIssuedAtUnixMs { get; set; }

        /// <summary>Unix timestamp (ms) when the secret expires and must be re-fetched.</summary>
        [JsonPropertyName("device_file_protection_expires_at_ms")]
        public long? DeviceFileProtectionExpiresAtUnixMs { get; set; }

        /// <summary>
        /// Scheme 1 uses AES-256-CBC, HMAC-SHA256 and PBKDF2-SHA256.
        /// Zero means no secret has been fetched.
        /// </summary>
        [JsonPropertyName("device_file_protection_scheme_version")]
        public int DeviceFileProtectionSchemeVersion { get; set; }

        [JsonPropertyName("device_file_protection_pbkdf2_iterations")]
        public int DeviceFileProtectionPbkdf2Iterations { get; set; }

        /// <summary>
        /// An expired secret can still open cached files during renewal.
        /// Session expiry limits offline use.
        /// </summary>
        [JsonIgnore]
        public bool HasDeviceFileProtectionSecret =>
            DeviceFileProtectionSecret != null
            && DeviceFileProtectionSecret.Length == 32
            && DeviceFileProtectionSchemeVersion >= GI_Subtitles.Services.Network.KaptionApiClient.FileProtectionSchemeVersion
            && DeviceFileProtectionPbkdf2Iterations >= GI_Subtitles.Services.Network.KaptionApiClient.MinPbkdf2Iterations;

        [JsonIgnore]
        public bool FileKeyNeedsRenewal =>
            !HasDeviceFileProtectionSecret
            || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= DeviceFileProtectionExpiresAtUnixMs;
    }

    /// <summary>
    /// Store base64 of the DPAPI-protected JSON. Unreadable data requires a new sign-in.
    /// </summary>
    public static class ActivationStore
    {
        private const string FileName = "activation.dat";

        // This public constant separates the application's DPAPI data from
        // other uses under the same Windows account.
        private static readonly byte[] DpapiEntropy =
        {
            0x4B, 0x61, 0x70, 0x74, 0x69, 0x6F, 0x6E, 0x21,  // "Kaption!"
            0x61, 0x63, 0x74, 0x69, 0x76, 0x61, 0x74, 0x69,  // "activati"
            0x6F, 0x6E, 0x2D, 0x65, 0x6E, 0x74, 0x72, 0x6F,  // "on-entro"
            0x70, 0x79, 0x2D, 0x76, 0x31, 0x2E, 0x30, 0x30,  // "py-v1.00"
        };

        private static readonly object _ioLock = new object();

        private static string FilePath =>
            Path.Combine(Data.GameDataPaths.Root, FileName);

        /// <summary>
        /// Finish writing the temporary file before replacing the saved activation.
        /// </summary>
        public static void Save(ActivationData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            lock (_ioLock)
            {
                try
                {
                    string json = JsonSerializer.Serialize(data, JsonDefaults.Options);
                    byte[] plaintext = Encoding.UTF8.GetBytes(json);

                    byte[] protectedBlob = ProtectedData.Protect(
                        plaintext,
                        DpapiEntropy,
                        DataProtectionScope.CurrentUser);

                    string encoded = Convert.ToBase64String(protectedBlob);

                    string path = FilePath;
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, encoded, Encoding.ASCII);

                    SafeFile.Replace(tmp, path);

                    Logger.Log.Info(
                        $"Activation saved (tier={data.Tier}, expires {data.ExpiresAtUtc:u}, " +
                        $"hasFileProtSecret={data.HasDeviceFileProtectionSecret}, " +
                        $"secretLen={data.DeviceFileProtectionSecret?.Length ?? 0}).");
                }
                catch (CryptographicException ex)
                {
                    Logger.Log.Error($"DPAPI protect failed while saving activation: {ex.Message}");
                    throw;
                }
                catch (IOException ex)
                {
                    Logger.Log.Error($"IO error saving activation: {ex.Message}");
                    throw;
                }
            }
        }

        public static ActivationData Load()
        {
            lock (_ioLock)
            {
                string path = FilePath;
                if (!File.Exists(path))
                    return null;

                try
                {
                    string encoded = File.ReadAllText(path, Encoding.ASCII);
                    if (string.IsNullOrWhiteSpace(encoded))
                        return null;

                    byte[] protectedBlob;
                    try { protectedBlob = Convert.FromBase64String(encoded.Trim()); }
                    catch (FormatException ex)
                    {
                        Logger.Log.Warn($"Activation file is not valid base64: {ex.Message}");
                        return null;
                    }

                    byte[] plaintext;
                    try
                    {
                        plaintext = ProtectedData.Unprotect(
                            protectedBlob,
                            DpapiEntropy,
                            DataProtectionScope.CurrentUser);
                    }
                    catch (CryptographicException ex)
                    {
                        // A copied file or reset Windows profile can invalidate DPAPI protection.
                        // Prompt for sign-in again.
                        Logger.Log.Warn($"Could not decrypt activation blob (user profile changed?): {ex.Message}");
                        return null;
                    }

                    string json = Encoding.UTF8.GetString(plaintext);
                    var data = JsonSerializer.Deserialize<ActivationData>(json, JsonDefaults.Options);
                    if (data == null || string.IsNullOrEmpty(data.DeviceSessionJwt))
                    {
                        Logger.Log.Warn("Activation blob decoded but contained no session token.");
                        return null;
                    }
                    return data;
                }
                catch (IOException ex)
                {
                    Logger.Log.Warn($"Could not read activation file: {ex.Message}");
                    return null;
                }
                catch (JsonException ex)
                {
                    Logger.Log.Warn($"Activation JSON was malformed: {ex.Message}");
                    return null;
                }
                catch (Exception ex)
                {
                    // A corrupt activation must not prevent startup.
                    Logger.Log.Warn($"Unexpected failure loading activation: {ex.Message}");
                    return null;
                }
            }
        }

        public static void Clear()
        {
            lock (_ioLock)
            {
                string path = FilePath;
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        Logger.Log.Info("Activation file cleared (sign-out).");
                    }
                }
                catch (IOException ex)
                {
                    Logger.Log.Warn($"Could not delete activation file: {ex.Message}");
                }
            }
        }
    }
}
