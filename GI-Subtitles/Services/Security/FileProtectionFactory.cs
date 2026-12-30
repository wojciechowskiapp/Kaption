using System;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// Startup must obtain a device secret before creating the service.
    /// No usable secret ships with the client.
    /// </summary>
    public static class FileProtectionFactory
    {
        public static IFileProtectionService Create()
        {
            ActivationData activation = ResolveActivation();
            if (activation == null || !activation.HasDeviceFileProtectionSecret)
            {
                // Signed-out end-to-end runs use a random key that never leaves this process.
                if (Common.E2EMode.IsActive) return new ServerKeyFileProtectionService(() => E2EActivation.Value);
                throw new InvalidOperationException(
                    "FileProtectionFactory.Create called before a per-device secret "
                    + "was provisioned. Foreground bootstrap (App.OnStartup) must run "
                    + "and succeed before any file-protection consumer is constructed. "
                    + "If you see this in production it means the bootstrap silently "
                    + "skipped — investigate the StartupStatus event.");
            }

            return new ServerKeyFileProtectionService(ResolveActivation);
        }

        private static readonly Lazy<ActivationData> E2EActivation = new(() =>
        {
            byte[] secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            return new ActivationData
            {
                DeviceFileProtectionSecret = secret,
                DeviceFileProtectionSchemeVersion = Network.KaptionApiClient.FileProtectionSchemeVersion,
                DeviceFileProtectionPbkdf2Iterations = 100_000,
            };
        });

        // Prefer live activation because a disk save can fail after bootstrap succeeds.
        // Read disk only without a service.
        private static ActivationData ResolveActivation()
        {
            var license = GI_Subtitles.App.LicenseService;
            var live = license?.CurrentActivation;
            if (live != null)
            {
                if (live.HasDeviceFileProtectionSecret) _lastWithKey = live;
                return live;
            }
            // Loaded data can still open files after sign-out.
            // The session gate prevents further reading.
            if (license != null && _lastWithKey is { } last) return last;
            return ActivationStore.Load();
        }

        private static volatile ActivationData _lastWithKey;
    }
}
