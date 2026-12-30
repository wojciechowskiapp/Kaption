// The synthetic activation uses a fixed seed so services derive the same keys on the same machine.
// Only the machine fingerprint varies.

using System;
using System.Reflection;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;

namespace GI_Test
{
    internal static class TestProtection
    {
        public static ActivationData FakeActivation(int seed = 0xA17C6)
        {
            byte[] secret = new byte[32];
            int s = seed;
            for (int i = 0; i < secret.Length; i++)
            {
                s = unchecked(s * 1103515245 + 12345);
                secret[i] = (byte)((s >> 16) & 0xFF);
            }

            return new ActivationData
            {
                UserId = "test-user",
                Email = "test@example.invalid",
                ActivationId = "test-activation",
                DeviceSessionJwt = "fake-jwt-for-tests",
                ExpiresAtUnix = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds(),
                StoredAtUtc = DateTime.UtcNow,
                DeviceFileProtectionSecret = secret,
                DeviceFileProtectionIssuedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                DeviceFileProtectionExpiresAtUnixMs =
                    DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds(),
                DeviceFileProtectionSchemeVersion = KaptionApiClient.FileProtectionSchemeVersion,
                DeviceFileProtectionPbkdf2Iterations = 100_000,
            };
        }

        public static IFileProtectionService Create(int seed = 0xA17C6)
        {
            ActivationData act = FakeActivation(seed);
            return new ServerKeyFileProtectionService(() => act);
        }

        // Install the fake before SettingsWindow field initializers can read the user's activation.
        // Omit the session token to prevent API calls and mark the service disposed so revocation cannot delete real credentials.
        public static IDisposable UseFakeLicense(int seed = 0xA17C6)
        {
            ActivationData activation = FakeActivation(seed);
            activation.DeviceSessionJwt = null;
            return new FakeLicenseScope(activation);
        }

        private sealed class FakeLicenseScope : IDisposable
        {
            private static readonly PropertyInfo AppLicense =
                typeof(GI_Subtitles.App).GetProperty(nameof(GI_Subtitles.App.LicenseService), BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMemberException(nameof(GI_Subtitles.App), nameof(GI_Subtitles.App.LicenseService));

            private static readonly FieldInfo Current = Field("_current");
            private static readonly FieldInfo Disposed = Field("_disposed");

            private readonly LicenseService _previous;
            private bool _restored;

            public FakeLicenseScope(ActivationData activation)
            {
                _previous = GI_Subtitles.App.LicenseService;
                // The public constructor only reads a stored activation (no network, no write); the fake replaces it.
                var fake = new LicenseService(new KaptionApiClient());
                Current.SetValue(fake, activation);
                Disposed.SetValue(fake, true);
                AppLicense.SetValue(null, fake);
            }

            public void Dispose()
            {
                if (_restored) return;
                _restored = true;
                AppLicense.SetValue(null, _previous);
            }

            private static FieldInfo Field(string name) =>
                typeof(LicenseService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(nameof(LicenseService), name);
        }
    }
}
