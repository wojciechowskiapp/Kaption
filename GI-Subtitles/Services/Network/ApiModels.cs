using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace GI_Subtitles.Services.Network
{
    /// <summary>
    /// Send lowercase SHA-256 hex per hardware ID.
    /// The server accepts two of three matches to tolerate WMI failures.
    /// </summary>
    public readonly struct MachineFingerprintPayload
    {
        [JsonPropertyName("cpu")]
        public string Cpu { get; }

        [JsonPropertyName("mobo")]
        public string Mobo { get; }

        [JsonPropertyName("disk")]
        public string Disk { get; }

        public MachineFingerprintPayload(string cpu, string mobo, string disk)
        {
            Cpu = cpu ?? throw new ArgumentNullException(nameof(cpu));
            Mobo = mobo ?? throw new ArgumentNullException(nameof(mobo));
            Disk = disk ?? throw new ArgumentNullException(nameof(disk));
        }
    }

    /// <summary>JSON names must match POST /api/license/activate.</summary>
    public sealed class ActivateRequest
    {
        /// <summary>The 60s device activation JWT received on the loopback callback.</summary>
        [JsonPropertyName("activation_token")]
        public string ActivationToken { get; }

        [JsonPropertyName("fingerprint")]
        public MachineFingerprintPayload Fingerprint { get; }

        [JsonPropertyName("device_name")]
        public string DeviceName { get; }

        public ActivateRequest(string activationToken, MachineFingerprintPayload fingerprint, string deviceName)
        {
            ActivationToken = activationToken ?? throw new ArgumentNullException(nameof(activationToken));
            Fingerprint = fingerprint;
            DeviceName = deviceName ?? "unknown-device";
        }
    }

    /// <summary>
    /// Verify the Ed25519 signature offline and match the local
    /// fingerprint before trusting this payload.
    /// </summary>
    public sealed class ActivationBlobPayload
    {
        [JsonPropertyName("user_id")]
        [JsonPropertyOrder(0)]
        [JsonInclude]
        public string UserId { get; private set; }

        [JsonPropertyName("activation_id")]
        [JsonPropertyOrder(1)]
        [JsonInclude]
        public string ActivationId { get; private set; }

        [JsonPropertyName("machine_fingerprint_hash")]
        [JsonPropertyOrder(2)]
        [JsonInclude]
        public string MachineFingerprintHash { get; private set; }

        [JsonPropertyName("user_key_component_b64")]
        [JsonPropertyOrder(3)]
        [JsonInclude]
        public string UserKeyComponentB64 { get; private set; }

        /// <summary>
        /// All users share this 32-byte base64-encoded R2 key.
        /// Activation gates access to encrypted downloads.
        /// </summary>
        [JsonPropertyName("distribution_key_b64")]
        [JsonPropertyOrder(4)]
        [JsonInclude]
        public string DistributionKeyB64 { get; private set; }

        [JsonPropertyName("expires_at")]
        [JsonPropertyOrder(5)]
        [JsonInclude]
        public long ExpiresAt { get; private set; }

        public byte[] DecodeDistributionKey()
        {
            if (string.IsNullOrEmpty(DistributionKeyB64)) return null;
            try
            {
                var bytes = Convert.FromBase64String(DistributionKeyB64);
                return bytes.Length == 32 ? bytes : null;
            }
            catch (FormatException) { return null; }
        }
    }

    /// <summary>Activation and /api/me share this user shape.</summary>
    public sealed class UserPublic
    {
        [JsonPropertyName("id")] [JsonInclude] public string Id { get; private set; }
        [JsonPropertyName("email")] [JsonInclude] public string Email { get; private set; }
        [JsonPropertyName("name")] [JsonInclude] public string Name { get; private set; }
        [JsonPropertyName("avatar_url")] [JsonInclude] public string AvatarUrl { get; private set; }
        [JsonPropertyName("provider")] [JsonInclude] public string Provider { get; private set; }

        /// <summary>
        /// Permanent account flags live here. New accounts default to free_beta.
        /// </summary>
        [JsonPropertyName("tier")] [JsonInclude] public string Tier { get; private set; }

        /// <summary>
        /// Use the higher of the base tier and active grants for UI decisions.
        /// </summary>
        [JsonPropertyName("effective_tier")] [JsonInclude] public string EffectiveTier { get; private set; }

        /// <summary>
        /// Unix seconds for the longest active licence. Null when no grant raises the tier.
        /// </summary>
        [JsonPropertyName("paid_until")] [JsonInclude] public long? PaidUntil { get; private set; }

        [JsonPropertyName("created_at")] [JsonInclude] public long CreatedAt { get; private set; }
    }

    public sealed class ActivateResponse
    {
        [JsonPropertyName("activation_id")]
        [JsonInclude]
        public string ActivationId { get; private set; }

        /// <summary>Bearer token for licence calls, valid for 30 days.</summary>
        [JsonPropertyName("device_session_token")]
        [JsonInclude]
        public string DeviceSessionToken { get; private set; }

        [JsonPropertyName("device_session_expires_at")]
        [JsonInclude]
        public long DeviceSessionExpiresAt { get; private set; }

        [JsonPropertyName("activation_blob")]
        [JsonInclude]
        public ActivationBlobPayload ActivationBlob { get; private set; }

        /// <summary>Base64 Ed25519 signature over JSON.stringify(activation_blob).</summary>
        [JsonPropertyName("activation_blob_signature")]
        [JsonInclude]
        public string ActivationBlobSignature { get; private set; }

        [JsonPropertyName("soft_expires_at")]
        [JsonInclude]
        public long SoftExpiresAt { get; private set; }

        [JsonPropertyName("hard_expires_at")]
        [JsonInclude]
        public long HardExpiresAt { get; private set; }

        [JsonPropertyName("user")]
        [JsonInclude]
        public UserPublic User { get; private set; }

        public byte[] DecodeUserKeyComponent()
        {
            var b64 = ActivationBlob?.UserKeyComponentB64;
            if (string.IsNullOrEmpty(b64)) return null;
            try { return Convert.FromBase64String(b64); }
            catch (FormatException) { return null; }
        }

        public byte[] DecodeDistributionKey() => ActivationBlob?.DecodeDistributionKey();
    }

    /// <summary>
    /// Send only positive OCR-active seconds for referral credit.
    /// The server caps each heartbeat at 3600.
    /// </summary>
    public sealed class HeartbeatRequest
    {
        [JsonPropertyName("active_seconds")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ActiveSeconds { get; }

        /// <summary>Usage counts require explicit opt-in.</summary>
        [JsonPropertyName("usage")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public UsagePayload Usage { get; }

        /// <summary>The account's play statistics that changed (Services/Usage/AccountDays.cs).</summary>
        [JsonPropertyName("days")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<PlayDay> Days { get; }

        public HeartbeatRequest(int? activeSeconds, UsagePayload usage = null, IReadOnlyList<PlayDay> days = null)
        {
            ActiveSeconds = activeSeconds;
            Usage = usage;
            Days = days;
        }
    }

    /// <summary>This PC's running totals for one local day and game: numbers and character ids, never text.</summary>
    public sealed record PlayDay(
        [property: JsonPropertyName("day")] string Day,
        [property: JsonPropertyName("game")] string Game,
        [property: JsonPropertyName("seconds")] int Seconds,
        [property: JsonPropertyName("lines")] int Lines,
        [property: JsonPropertyName("quick")] int? Quick,
        [property: JsonPropertyName("hours")] IReadOnlyList<int> Hours,
        [property: JsonPropertyName("characters")] IReadOnlyDictionary<string, int> Characters);

    /// <summary>
    /// Only fixed labels and numbers from
    /// contracts/api/license-heartbeat-request.schema.json are allowed.
    /// </summary>
    public sealed record UsagePayload(
        [property: JsonPropertyName("day")] string Day,
        [property: JsonPropertyName("events")] IReadOnlyList<UsageCount> Events)
    {
        [JsonPropertyName("v")]
        public int Version => 1;
    }

    /// <summary>
    /// Omitted fields mean no label or game, one occurrence, no first-use flag and today's date.
    /// </summary>
    public sealed record UsageCount(
        [property: JsonPropertyName("e")] string Event,
        [property: JsonPropertyName("d")] string Word,
        [property: JsonPropertyName("g")] string Game,
        [property: JsonPropertyName("n")] long? Times,
        [property: JsonPropertyName("f")] int? First,
        [property: JsonPropertyName("day")] string Day);

    public sealed class HeartbeatResponse
    {
        /// <summary>The server stored the usage counts, or may have: forget them.</summary>
        [JsonPropertyName("usage_ok")]
        [JsonInclude]
        public bool UsageOk { get; private set; }

        /// <summary>The account's own switch for play statistics. Null from a server that does not know it, or could not say.</summary>
        [JsonPropertyName("play_stats")]
        [JsonInclude]
        public bool? PlayStats { get; private set; }

        /// <summary>The server stored the days this call carried.</summary>
        [JsonPropertyName("days_ok")]
        [JsonInclude]
        public bool DaysOk { get; private set; }

        /// <summary>This answers the first transport attempt, the only one that carries usage counts.</summary>
        [JsonIgnore]
        public bool AnsweredFirstAttempt { get; internal set; }

        [JsonPropertyName("ok")]
        [JsonInclude]
        public bool Ok { get; private set; }

        [JsonPropertyName("last_heartbeat")]
        [JsonInclude]
        public long LastHeartbeat { get; private set; }

        [JsonPropertyName("soft_expires_at")]
        [JsonInclude]
        public long SoftExpiresAt { get; private set; }

        [JsonPropertyName("hard_expires_at")]
        [JsonInclude]
        public long HardExpiresAt { get; private set; }

        /// <summary>A heartbeat can raise the tier mid-session without reactivation.</summary>
        [JsonPropertyName("effective_tier")]
        [JsonInclude]
        public string EffectiveTier { get; private set; }

        [JsonPropertyName("paid_until")]
        [JsonInclude]
        public long? PaidUntil { get; private set; }
    }

    // The files and machines endpoints wrap arrays in an items object.
    internal sealed class ApiListEnvelope<T>
    {
        [JsonPropertyName("items")]
        [JsonInclude]
        public IReadOnlyList<T> Items { get; private set; }
    }

    public sealed class FileMetadata
    {
        [JsonPropertyName("id")]
        [JsonInclude]
        public string FileVersionId { get; private set; }

        [JsonPropertyName("game")]
        [JsonInclude]
        public string Game { get; private set; }

        [JsonPropertyName("language")]
        [JsonInclude]
        public string Language { get; private set; }

        [JsonPropertyName("version")]
        [JsonInclude]
        public string Version { get; private set; }

        [JsonPropertyName("file_size")]
        [JsonInclude]
        public long Size { get; private set; }

        [JsonPropertyName("file_sha256")]
        [JsonInclude]
        public string Sha256 { get; private set; }

        /// <summary>
        /// Plaintext SHA-256 survives re-encryption. Equal hashes allow a revision change without downloading again.
        /// Older servers may omit it.
        /// </summary>
        [JsonPropertyName("pack_sha256")]
        [JsonInclude]
        public string PackSha256 { get; private set; }

        /// <summary>The same hash under the publish pipeline's own name, accepted as an alias of <see cref="PackSha256"/>.</summary>
        [JsonPropertyName("plaintext_sha256")]
        [JsonInclude]
        public string PlaintextSha256 { get; private set; }

        [JsonIgnore]
        public string ContentSha256 => !string.IsNullOrWhiteSpace(PackSha256) ? PackSha256
            : !string.IsNullOrWhiteSpace(PlaintextSha256) ? PlaintextSha256 : null;

        [JsonPropertyName("min_tier")]
        [JsonInclude]
        public string MinTier { get; private set; }

        [JsonPropertyName("released_at")]
        [JsonInclude]
        public long ReleasedAt { get; private set; }
    }

    /// <summary>
    /// One bundle per game and version. Dialogue indexes use language-independent hash IDs.
    /// </summary>
    public sealed class GamedataMetadata
    {
        [JsonPropertyName("id")]
        [JsonInclude]
        public string GamedataVersionId { get; private set; }

        [JsonPropertyName("game")]
        [JsonInclude]
        public string Game { get; private set; }

        [JsonPropertyName("version")]
        [JsonInclude]
        public string Version { get; private set; }

        [JsonPropertyName("file_size")]
        [JsonInclude]
        public long Size { get; private set; }

        [JsonPropertyName("file_sha256")]
        [JsonInclude]
        public string Sha256 { get; private set; }

        [JsonPropertyName("min_tier")]
        [JsonInclude]
        public string MinTier { get; private set; }

        [JsonPropertyName("released_at")]
        [JsonInclude]
        public long ReleasedAt { get; private set; }
    }

    /// <summary>
    /// The server filters by tier and time. Severity is lowercase info, warn or critical.
    /// </summary>
    public sealed class AnnouncementPublic
    {
        [JsonPropertyName("id")]
        [JsonInclude]
        public string Id { get; private set; }

        [JsonPropertyName("title")]
        [JsonInclude]
        public string Title { get; private set; }

        [JsonPropertyName("body")]
        [JsonInclude]
        public string Body { get; private set; }

        [JsonPropertyName("severity")]
        [JsonInclude]
        public string Severity { get; private set; }

        [JsonPropertyName("link_url")]
        [JsonInclude]
        public string LinkUrl { get; private set; }

        [JsonPropertyName("link_label")]
        [JsonInclude]
        public string LinkLabel { get; private set; }

        [JsonPropertyName("starts_at")]
        [JsonInclude]
        public long StartsAt { get; private set; }

        [JsonPropertyName("ends_at")]
        [JsonInclude]
        public long EndsAt { get; private set; }
    }

    /// <summary>The server may return only the error field.</summary>
    public sealed class ApiError
    {
        [JsonPropertyName("error")]
        public string Error { get; set; }

        [JsonPropertyName("message")]
        public string Message { get; set; }

        [JsonPropertyName("details")]
        public Dictionary<string, object> Details { get; set; }

        public string Describe()
        {
            if (!string.IsNullOrWhiteSpace(Message))
                return Message;
            if (!string.IsNullOrWhiteSpace(Error))
                return Error;
            return "unknown_error";
        }
    }

    /// <summary>
    /// The server already records account email, IP and user agent.
    /// Send only the note and optional metadata.
    /// </summary>
    public sealed class FeedbackRequest
    {
        [JsonPropertyName("message")]
        public string Message { get; }

        /// <summary>The server accepts web and desktop sources.</summary>
        [JsonPropertyName("client_kind")]
        public string ClientKind { get; }

        [JsonPropertyName("client_version")]
        public string ClientVersion { get; }

        [JsonPropertyName("game")]
        public string Game { get; }

        [JsonPropertyName("report")]
        public System.Text.Json.Nodes.JsonNode Report { get; }

        public FeedbackRequest(string message, string clientVersion, string game = null, string report = null)
        {
            Message = message ?? throw new ArgumentNullException(nameof(message));
            ClientKind = "desktop";
            ClientVersion = clientVersion;
            Game = game?.Trim().ToLowerInvariant();
            Report = report == null ? null : System.Text.Json.Nodes.JsonNode.Parse(report);
        }
    }

    public sealed class DeviceReportRequest
    {
        /// <summary>When the run began, in Unix seconds: the run's id.</summary>
        [JsonPropertyName("session")]
        public long Session { get; init; }

        [JsonPropertyName("game")]
        public string Game { get; init; }

        [JsonPropertyName("version")]
        public string Version { get; init; }

        [JsonPropertyName("report")]
        public System.Text.Json.Nodes.JsonNode Report { get; init; }
    }

    /// <summary>The server sets attachment count and size limits per note.</summary>
    public sealed class FeedbackFileRules
    {
        [JsonPropertyName("max")]
        public int Max { get; set; }

        [JsonPropertyName("max_bytes")]
        public long MaxBytes { get; set; }
    }

    public sealed class FeedbackResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("id")]
        public string Id { get; set; }

        /// <summary>Null: this server takes no files (an older one, or its store is off).</summary>
        [JsonPropertyName("files")]
        public FeedbackFileRules Files { get; set; }
    }

    /// <summary>
    /// Only the server knows invitees' activity over time and can count active referrals.
    /// </summary>
    public sealed class ReferralStats
    {
        [JsonPropertyName("invited")]
        public int Invited { get; set; }

        /// <summary>Signed up but haven't cleared the activity bar yet.</summary>
        [JsonPropertyName("pending")]
        public int Pending { get; set; }

        /// <summary>Counted toward the 25 / 50 reward tiers.</summary>
        [JsonPropertyName("active")]
        public int Active { get; set; }

        /// <summary>Flagged as self-referral / fraud — excluded from totals.</summary>
        [JsonPropertyName("invalid")]
        public int Invalid { get; set; }

        /// <summary>Banked days are separate from rewards and can extend paid access.</summary>
        [JsonPropertyName("bonus_days_banked")]
        public int BonusDaysBanked { get; set; }
    }

    public sealed class ReferralReward
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        /// <summary>Reward tiers are tier_25 and tier_50.</summary>
        [JsonPropertyName("reward_type")]
        public string RewardType { get; set; }

        [JsonPropertyName("amount_crystals_nominal")]
        public int AmountCrystalsNominal { get; set; }

        [JsonPropertyName("amount_value_cents")]
        public int AmountValueCents { get; set; }

        /// <summary>
        /// Known states are pending, claim_submitted, approved, delivered and rejected.
        /// Treat others as read-only.
        /// </summary>
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }

        [JsonPropertyName("claimed_at")]
        public long? ClaimedAt { get; set; }

        [JsonPropertyName("approved_at")]
        public long? ApprovedAt { get; set; }

        [JsonPropertyName("delivered_at")]
        public long? DeliveredAt { get; set; }

        /// <summary>Reviewers may include a rejection reason or delivery details.</summary>
        [JsonPropertyName("admin_notes")]
        public string AdminNotes { get; set; }
    }

    /// <summary>
    /// The server masks invitee email addresses for privacy.
    /// Minutes and active days explain progress while pending.
    /// </summary>
    public sealed class ReferralInvitee
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        [JsonPropertyName("email_hint")]
        public string EmailHint { get; set; }

        /// <summary>"pending" | "active" | "invalid"</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }

        [JsonPropertyName("became_active_at")]
        public long? BecameActiveAt { get; set; }

        /// <summary>
        /// Unix seconds, 30 days after creation. Later play cannot activate an expired referral.
        /// </summary>
        [JsonPropertyName("activity_window_expires_at")]
        public long ActivityWindowExpiresAt { get; set; }

        [JsonPropertyName("runtime_minutes")]
        public int RuntimeMinutes { get; set; }

        [JsonPropertyName("active_day_count")]
        public int ActiveDayCount { get; set; }

        /// <summary>
        /// Invalid rows expose only flagged. Detailed reasons stay with administrators.
        /// </summary>
        [JsonPropertyName("invalidation_hint")]
        public string InvalidationHint { get; set; }
    }

    /// <summary>
    /// Both referral endpoints return this shape. Only ensure-code creates missing codes.
    /// </summary>
    public sealed class ReferralMeResponse
    {
        [JsonPropertyName("code")]
        public string Code { get; set; }

        [JsonPropertyName("share_url")]
        public string ShareUrl { get; set; }

        [JsonPropertyName("stats")]
        public ReferralStats Stats { get; set; }

        [JsonPropertyName("rewards")]
        public List<ReferralReward> Rewards { get; set; }

        [JsonPropertyName("invitees")]
        public List<ReferralInvitee> Invitees { get; set; }

        /// <summary>
        /// Prefer the value in stats. Use the top-level copy only when stats is missing.
        /// </summary>
        [JsonPropertyName("bonus_days_banked")]
        public int BonusDaysBanked { get; set; }
    }

    /// <summary>
    /// Submit within seven days of signup.
    /// Unknown codes return 400, self-referrals 403 and duplicates 409.
    /// </summary>
    public sealed class AttributeReferralRequest
    {
        [JsonPropertyName("code")]
        public string Code { get; }

        public AttributeReferralRequest(string code)
        {
            Code = code ?? throw new ArgumentNullException(nameof(code));
        }
    }

    /// <summary>
    /// Collect only the contact details needed for delivery.
    /// Rewards require no name or postal address.
    /// </summary>
    public sealed class ClaimReferralRewardRequest
    {
        /// <summary>"paypal" | "amazon_gc" | "hoyolab_uid"</summary>
        [JsonPropertyName("delivery_method")]
        public string DeliveryMethod { get; }

        /// <summary>
        /// Send an object with email for PayPal or Amazon, uid
        /// and region for HoYoLAB. Never log it.
        /// </summary>
        [JsonPropertyName("contact_info")]
        public ClaimContactInfo ContactInfo { get; }

        public ClaimReferralRewardRequest(string deliveryMethod, ClaimContactInfo contactInfo)
        {
            DeliveryMethod = deliveryMethod ?? throw new ArgumentNullException(nameof(deliveryMethod));
            ContactInfo = contactInfo ?? throw new ArgumentNullException(nameof(contactInfo));
        }
    }

    /// <summary>Omit unused contact fields from JSON.</summary>
    public sealed class ClaimContactInfo
    {
        [JsonPropertyName("email")]
        public string Email { get; init; }

        [JsonPropertyName("uid")]
        public string Uid { get; init; }

        /// <summary>"na" | "eu" | "asia" | "tw_hk_mo"</summary>
        [JsonPropertyName("region")]
        public string Region { get; init; }
    }

    public sealed class ClaimReferralRewardResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("reward")]
        public ReferralReward Reward { get; set; }
    }

    /// <summary>
    /// Combine the 32-byte unpadded base64url secret with the local fingerprint to derive AES and HMAC keys.
    /// Bound server-supplied PBKDF2 iterations to 50,000–500,000 to limit startup cost.
    /// </summary>
    public sealed class FileProtectionKeyResponse
    {
        [JsonPropertyName("device_secret_b64")]
        public string DeviceSecretB64 { get; set; }

        [JsonPropertyName("issued_at")]
        public string IssuedAt { get; set; }

        [JsonPropertyName("expires_at")]
        public string ExpiresAt { get; set; }

        /// <summary>Scheme version. Clients reject anything they don't recognise.</summary>
        [JsonPropertyName("version")]
        public int Version { get; set; }

        /// <summary>Human-informational string. Clients key off <see cref="Version"/> only.</summary>
        [JsonPropertyName("algorithm")]
        public string Algorithm { get; set; }

        [JsonPropertyName("pbkdf2_iterations")]
        public int PbkdfIterations { get; set; }
    }
}
